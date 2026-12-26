using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Purview.ValueObjects.SourceGenerator.Analyzers;

/// <summary>
/// Discovers the primary-key properties Entity Framework Core maps as non-nullable for the entity
/// types visible in a compilation. Explicit configuration comes from the core conventions, <c>[Key]</c>
/// and <c>[PrimaryKey]</c> attributes, and statically visible fluent <c>HasKey</c> calls. Configuration
/// that cannot be resolved from source is deliberately ignored; the caller keeps its conservative
/// diagnostic behaviour for those types.
/// </summary>
static class EntityFrameworkKeyDiscovery
{
	const string KeyAttributeMetadataName = "System.ComponentModel.DataAnnotations.KeyAttribute";
	const string PrimaryKeyAttributeMetadataName = "Microsoft.EntityFrameworkCore.PrimaryKeyAttribute";
	const string EFBuilderNamespace = "Microsoft.EntityFrameworkCore.Metadata.Builders";
	const string EntityTypeBuilderMetadataName = "EntityTypeBuilder";
	const string GenericEntityTypeBuilderMetadataName = "EntityTypeBuilder`1";
	const string ModelBuilderMetadataName = "ModelBuilder";
	const string EFCoreNamespace = "Microsoft.EntityFrameworkCore";

	/// <summary>
	/// Returns the key properties for each mapped type. A type with no keys has an empty set.
	/// </summary>
	public static Dictionary<INamedTypeSymbol, HashSet<IPropertySymbol>> Discover(
		Compilation compilation,
		IEnumerable<INamedTypeSymbol> mappedTypes,
		CancellationToken cancellationToken
	)
	{
		Dictionary<INamedTypeSymbol, HashSet<IPropertySymbol>> keys = new(SymbolEqualityComparer.Default);
		var keyAttribute = compilation.GetTypeByMetadataName(KeyAttributeMetadataName);
		var primaryKeyAttribute = compilation.GetTypeByMetadataName(PrimaryKeyAttributeMetadataName);

		foreach (var type in mappedTypes)
		{
			cancellationToken.ThrowIfCancellationRequested();
			CollectDeclaredKeys(type, keyAttribute, primaryKeyAttribute, GetOrAdd(keys, type));
		}

		CollectFluentKeys(compilation, keys, cancellationToken);
		return keys;
	}

	static HashSet<IPropertySymbol> GetOrAdd(
		Dictionary<INamedTypeSymbol, HashSet<IPropertySymbol>> keys,
		INamedTypeSymbol entityType
	)
	{
		if (!keys.TryGetValue(entityType, out var properties))
		{
			properties = new HashSet<IPropertySymbol>(SymbolEqualityComparer.Default);
			keys.Add(entityType, properties);
		}

		return properties;
	}

	static void CollectDeclaredKeys(
		INamedTypeSymbol entityType,
		INamedTypeSymbol? keyAttribute,
		INamedTypeSymbol? primaryKeyAttribute,
		HashSet<IPropertySymbol> keys
	)
	{
		var conventionTypeName = entityType.Name + "Id";
		for (var current = entityType; current is not null; current = current.BaseType)
		{
			foreach (var property in current.GetMembers().OfType<IPropertySymbol>())
			{
				if (
					(keyAttribute is not null && HasAttribute(property.GetAttributes(), keyAttribute))
					|| string.Equals(property.Name, "Id", StringComparison.Ordinal)
					|| string.Equals(property.Name, conventionTypeName, StringComparison.Ordinal)
				)
				{
					keys.Add(property);
				}
			}
		}

		CollectPrimaryKeyAttributeKeys(entityType, primaryKeyAttribute, keys);
	}

	static void CollectPrimaryKeyAttributeKeys(
		INamedTypeSymbol entityType,
		INamedTypeSymbol? primaryKeyAttribute,
		HashSet<IPropertySymbol> keys
	)
	{
		if (primaryKeyAttribute is null)
			return;

		foreach (var attribute in entityType.GetAttributes())
		{
			if (!SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, primaryKeyAttribute))
				continue;

			foreach (var argument in attribute.ConstructorArguments)
			{
				if (argument.Kind == TypedConstantKind.Array)
				{
					foreach (var value in argument.Values)
						AddNamedProperty(entityType, value.Value as string, keys);
				}
				else
				{
					AddNamedProperty(entityType, argument.Value as string, keys);
				}
			}
		}
	}

	static void CollectFluentKeys(
		Compilation compilation,
		Dictionary<INamedTypeSymbol, HashSet<IPropertySymbol>> keys,
		CancellationToken cancellationToken
	)
	{
		foreach (var tree in compilation.SyntaxTrees)
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (ValueObjectSymbolInspector.IsGeneratedSyntaxTree(tree))
				continue;

			if (tree.GetRoot(cancellationToken) is not CompilationUnitSyntax root)
				continue;

			SemanticModel? semanticModel = null;
			foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
			{
				cancellationToken.ThrowIfCancellationRequested();
				if (!IsNamedHasKeyInvocation(invocation))
					continue;

				semanticModel ??= compilation.GetSemanticModel(tree);
				if (semanticModel.GetSymbolInfo(invocation, cancellationToken).Symbol is not IMethodSymbol method)
					continue;

				if (!IsEntityFrameworkHasKeyMethod(method))
					continue;

				var entityType = ResolveEntityType(method, invocation, semanticModel, depth: 0, cancellationToken);
				if (entityType is null)
					continue;

				CollectInvocationKeys(
					invocation,
					entityType,
					semanticModel,
					GetOrAdd(keys, entityType),
					cancellationToken
				);
			}
		}
	}

	static bool IsNamedHasKeyInvocation(InvocationExpressionSyntax invocation) =>
		invocation.Expression switch
		{
			MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText == "HasKey",
			MemberBindingExpressionSyntax binding => binding.Name.Identifier.ValueText == "HasKey",
			IdentifierNameSyntax identifier => identifier.Identifier.ValueText == "HasKey",
			GenericNameSyntax generic => generic.Identifier.ValueText == "HasKey",
			_ => false,
		};

	static bool IsEntityFrameworkHasKeyMethod(IMethodSymbol method)
	{
		var actualMethod = method.ReducedFrom ?? method;
		if (actualMethod.IsStatic || !string.Equals(actualMethod.Name, "HasKey", StringComparison.Ordinal))
			return false;

		var containingType = actualMethod.ContainingType?.OriginalDefinition;
		return IsType(containingType, EFBuilderNamespace, GenericEntityTypeBuilderMetadataName)
			|| IsType(containingType, EFBuilderNamespace, EntityTypeBuilderMetadataName);
	}

	static INamedTypeSymbol? ResolveEntityType(
		IMethodSymbol method,
		InvocationExpressionSyntax invocation,
		SemanticModel semanticModel,
		int depth,
		CancellationToken cancellationToken
	)
	{
		var containingType = (method.ReducedFrom ?? method).ContainingType;
		if (containingType is null)
			return null;

		if (IsType(containingType.OriginalDefinition, EFBuilderNamespace, GenericEntityTypeBuilderMetadataName))
			return containingType.TypeArguments.Length == 1
				? containingType.TypeArguments[0] as INamedTypeSymbol
				: null;

		if (
			IsType(containingType.OriginalDefinition, EFBuilderNamespace, EntityTypeBuilderMetadataName)
			&& invocation.Expression is MemberAccessExpressionSyntax memberAccess
		)
		{
			return TryResolveEntityTypeFromBuilderExpression(
				memberAccess.Expression,
				semanticModel,
				depth + 1,
				cancellationToken
			);
		}

		return null;
	}

	static INamedTypeSymbol? TryResolveEntityTypeFromBuilderExpression(
		ExpressionSyntax expression,
		SemanticModel semanticModel,
		int depth,
		CancellationToken cancellationToken
	)
	{
		if (depth > 16)
			return null;

		cancellationToken.ThrowIfCancellationRequested();
		expression = Unwrap(expression);

		if (semanticModel.GetTypeInfo(expression, cancellationToken).Type is INamedTypeSymbol expressionType)
		{
			if (
				IsType(expressionType.OriginalDefinition, EFBuilderNamespace, GenericEntityTypeBuilderMetadataName)
				&& expressionType.TypeArguments.Length == 1
				&& expressionType.TypeArguments[0] is INamedTypeSymbol entityType
			)
			{
				return entityType;
			}
		}

		if (expression is IdentifierNameSyntax or MemberAccessExpressionSyntax)
		{
			var symbol = semanticModel.GetSymbolInfo(expression, cancellationToken).Symbol;
			if (symbol is ILocalSymbol local)
			{
				var declarator = local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellationToken);
				if (declarator is VariableDeclaratorSyntax { Initializer.Value: { } initializer })
					return TryResolveEntityTypeFromBuilderExpression(
						initializer,
						semanticModel,
						depth + 1,
						cancellationToken
					);
			}
		}

		if (expression is InvocationExpressionSyntax invocation)
		{
			if (semanticModel.GetSymbolInfo(invocation, cancellationToken).Symbol is IMethodSymbol invokedMethod)
			{
				var actualMethod = invokedMethod.ReducedFrom ?? invokedMethod;
				if (
					string.Equals(actualMethod.Name, "Entity", StringComparison.Ordinal)
					&& IsType(
						actualMethod.ContainingType?.OriginalDefinition,
						EFCoreNamespace,
						ModelBuilderMetadataName
					)
				)
				{
					if (
						actualMethod.IsGenericMethod
						&& actualMethod.TypeArguments.Length == 1
						&& actualMethod.TypeArguments[0] is INamedTypeSymbol genericEntityType
					)
						return genericEntityType;

					if (invocation.ArgumentList.Arguments.Count == 1)
					{
						var argument = Unwrap(invocation.ArgumentList.Arguments[0].Expression);
						if (argument is TypeOfExpressionSyntax typeOf)
							return semanticModel.GetTypeInfo(typeOf.Type, cancellationToken).Type as INamedTypeSymbol;
					}
				}
			}

			if (invocation.Expression is MemberAccessExpressionSyntax chainedMember)
			{
				return TryResolveEntityTypeFromBuilderExpression(
					chainedMember.Expression,
					semanticModel,
					depth + 1,
					cancellationToken
				);
			}
		}

		return null;
	}

	static void CollectInvocationKeys(
		InvocationExpressionSyntax invocation,
		INamedTypeSymbol entityType,
		SemanticModel semanticModel,
		HashSet<IPropertySymbol> keys,
		CancellationToken cancellationToken
	)
	{
		foreach (var argument in invocation.ArgumentList.Arguments)
		{
			var expression = Unwrap(argument.Expression);
			if (expression is LambdaExpressionSyntax lambda)
			{
				CollectLambdaKeys(lambda, entityType, semanticModel, keys, cancellationToken);
				return;
			}
		}

		foreach (var argument in invocation.ArgumentList.Arguments)
		{
			cancellationToken.ThrowIfCancellationRequested();
			var expression = Unwrap(argument.Expression);
			if (expression is ArrayCreationExpressionSyntax array)
			{
				if (array.Initializer is not null)
				{
					foreach (var item in array.Initializer.Expressions)
						AddConstantPropertyName(entityType, item, semanticModel, keys, cancellationToken);
				}
			}
			else if (expression is ImplicitArrayCreationExpressionSyntax implicitArray)
			{
				foreach (var item in implicitArray.Initializer.Expressions)
					AddConstantPropertyName(entityType, item, semanticModel, keys, cancellationToken);
			}
			else
			{
				AddConstantPropertyName(entityType, expression, semanticModel, keys, cancellationToken);
			}
		}
	}

	static void CollectLambdaKeys(
		LambdaExpressionSyntax lambda,
		INamedTypeSymbol entityType,
		SemanticModel semanticModel,
		HashSet<IPropertySymbol> keys,
		CancellationToken cancellationToken
	)
	{
		var body = lambda.Body switch
		{
			ExpressionSyntax expression => expression,
			BlockSyntax block => block
				.Statements.OfType<ReturnStatementSyntax>()
				.Select(static statement => statement.Expression)
				.FirstOrDefault(static expression => expression is not null),
			_ => null,
		};
		if (body is null)
			return;

		CollectLambdaKeyExpression(body, entityType, semanticModel, keys, cancellationToken);
	}

	static void CollectLambdaKeyExpression(
		ExpressionSyntax expression,
		INamedTypeSymbol entityType,
		SemanticModel semanticModel,
		HashSet<IPropertySymbol> keys,
		CancellationToken cancellationToken
	)
	{
		cancellationToken.ThrowIfCancellationRequested();
		expression = Unwrap(expression);

		switch (expression)
		{
			case AnonymousObjectCreationExpressionSyntax anonymous:
				foreach (var initializer in anonymous.Initializers)
				{
					CollectLambdaKeyExpression(
						initializer.Expression,
						entityType,
						semanticModel,
						keys,
						cancellationToken
					);
				}
				break;

			case ArrayCreationExpressionSyntax array when array.Initializer is not null:
				foreach (var item in array.Initializer.Expressions)
					CollectLambdaKeyExpression(item, entityType, semanticModel, keys, cancellationToken);
				break;

			case ImplicitArrayCreationExpressionSyntax implicitArray:
				foreach (var item in implicitArray.Initializer.Expressions)
					CollectLambdaKeyExpression(item, entityType, semanticModel, keys, cancellationToken);
				break;

			case MemberAccessExpressionSyntax memberAccess:
				if (
					semanticModel.GetSymbolInfo(memberAccess, cancellationToken).Symbol is IPropertySymbol property
					&& IsPropertyDeclaredOnEntity(property, entityType)
				)
					keys.Add(property);
				break;

			case CastExpressionSyntax cast:
				CollectLambdaKeyExpression(cast.Expression, entityType, semanticModel, keys, cancellationToken);
				break;

			default:
				break;
		}
	}

	static void AddConstantPropertyName(
		INamedTypeSymbol entityType,
		ExpressionSyntax expression,
		SemanticModel semanticModel,
		HashSet<IPropertySymbol> keys,
		CancellationToken cancellationToken
	)
	{
		var constant = semanticModel.GetConstantValue(expression, cancellationToken);
		if (!constant.HasValue || constant.Value is not string propertyName)
			return;

		AddNamedProperty(entityType, propertyName, keys);
	}

	static void AddNamedProperty(INamedTypeSymbol entityType, string? propertyName, HashSet<IPropertySymbol> keys)
	{
		if (string.IsNullOrEmpty(propertyName))
			return;

		for (var current = entityType; current is not null; current = current.BaseType)
		{
			foreach (var member in current.GetMembers(propertyName!))
			{
				if (member is IPropertySymbol property)
				{
					keys.Add(property);
					return;
				}
			}
		}
	}

	static bool IsPropertyDeclaredOnEntity(IPropertySymbol property, INamedTypeSymbol entityType)
	{
		for (var current = entityType; current is not null; current = current.BaseType)
		{
			if (SymbolEqualityComparer.Default.Equals(property.ContainingType, current))
				return true;
		}

		return false;
	}

	static bool IsType(INamedTypeSymbol? type, string @namespace, string metadataName) =>
		type is not null
		&& string.Equals(type.MetadataName, metadataName, StringComparison.Ordinal)
		&& string.Equals(type.ContainingNamespace.ToDisplayString(), @namespace, StringComparison.Ordinal);

	static ExpressionSyntax Unwrap(ExpressionSyntax expression)
	{
		while (expression is ParenthesizedExpressionSyntax parenthesized)
			expression = parenthesized.Expression;

		return expression;
	}

	static bool HasAttribute(ImmutableArray<AttributeData> attributes, INamedTypeSymbol attributeType) =>
		attributes.Any(attribute =>
			SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, attributeType)
			|| SymbolEqualityComparer.Default.Equals(attribute.AttributeClass?.OriginalDefinition, attributeType)
		);
}
