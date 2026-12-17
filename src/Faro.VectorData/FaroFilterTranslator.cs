using System.Collections;
using System.Linq.Expressions;
using System.Reflection;
using Faro.Payload;
using Microsoft.Extensions.VectorData.ProviderServices;
using Microsoft.Extensions.VectorData.ProviderServices.Filter;
using FaroFilter = Faro.Filtering.Filter;

namespace Faro.VectorData;

/// <summary>
/// Translates the supported LINQ predicate subset used by
/// <c>VectorSearchOptions.Filter</c>, <c>HybridSearchOptions.Filter</c> and filtered record
/// retrieval into an immutable Faro filter.
/// </summary>
/// <remarks>
/// Supported: <c>&amp;&amp;</c>, <c>||</c>, <c>!</c>, equality/inequality on keyword (string, Guid),
/// bool and numeric (numbers, dates and times) fields, ranges on numeric fields, a bare bool field,
/// <c>Contains</c> for tags/keyword fields in either direction (also over an inline or captured
/// array of numbers), and <c>tags.Any(t =&gt; values.Contains(t))</c>. Comparing a field with
/// <see langword="null"/> translates to <c>Filter.IsNull</c> (constant for a non-nullable value-type
/// field). As in LINQ to Objects, a null value fails every comparison except <c>== null</c>, so a
/// negated comparison includes it. Captured variables and constants are inlined by the abstractions'
/// preprocessing visitor before translation. Everything else throws
/// <see cref="NotSupportedException"/> rather than being silently ignored.
/// </remarks>
internal sealed class FaroFilterTranslator<TRecord> : FilterTranslatorBase
    where TRecord : class
{
    private static readonly FaroFilter None = FaroFilter.Not(FaroFilter.All);

    private readonly IReadOnlyDictionary<string, FieldKind> _fields;
    private readonly string _collectionName;

    public FaroFilterTranslator(IReadOnlyDictionary<string, FieldKind> fields, string collectionName)
    {
        _fields = fields;
        _collectionName = collectionName;
    }

    public FaroFilter Translate(Expression<Func<TRecord, bool>> predicate, CollectionModel model)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        Expression body = PreprocessFilter(predicate, model, new FilterPreprocessingOptions
        {
            SupportsParameterization = false,
        });

        return TranslateExpression(body);
    }

    private FaroFilter TranslateExpression(Expression expression)
    {
        expression = StripConvert(expression);
        switch (expression)
        {
            case BinaryExpression binary when binary.NodeType is ExpressionType.AndAlso or ExpressionType.And:
                return FaroFilter.And(TranslateExpression(binary.Left), TranslateExpression(binary.Right));

            case BinaryExpression binary when binary.NodeType is ExpressionType.OrElse or ExpressionType.Or:
                return FaroFilter.Or(TranslateExpression(binary.Left), TranslateExpression(binary.Right));

            case UnaryExpression unary when unary.NodeType == ExpressionType.Not && unary.Operand.Type == typeof(bool):
                return FaroFilter.Not(TranslateExpression(unary.Operand));

            case BinaryExpression comparison when comparison.NodeType is ExpressionType.Equal or ExpressionType.NotEqual:
                return TranslateEquality(comparison);

            case BinaryExpression comparison when comparison.NodeType is
                ExpressionType.GreaterThan or ExpressionType.GreaterThanOrEqual or
                ExpressionType.LessThan or ExpressionType.LessThanOrEqual:
                return TranslateRange(comparison);

            case MethodCallExpression call when call.Method.Name == "Contains":
                return TranslateContains(call);

            case MethodCallExpression call when call.Method.Name == "Any" && call.Method.DeclaringType == typeof(Enumerable):
                return TranslateAny(call);

            case MethodCallExpression call when call.Method.Name == "Equals" && call.Method.DeclaringType == typeof(string):
                return TranslateStringEquals(call);

            case ConstantExpression constant when constant.Value is bool truth:
                return truth ? FaroFilter.All : None;

            default:
                // A bare bool field: r => r.Flag, or r => (bool)r["Flag"] for dynamic records.
                if (TryBindField(expression, out BoundField flag))
                {
                    if (flag.Kind != FieldKind.Bool)
                    {
                        throw Unsupported($"boolean comparison on field '{flag.Name}' of kind {flag.Kind}");
                    }

                    return FaroFilter.Eq(flag.Name, true);
                }

                throw Unsupported($"expression '{expression}'");
        }
    }

    private FaroFilter TranslateEquality(BinaryExpression comparison)
    {
        bool negate = comparison.NodeType == ExpressionType.NotEqual;
        if (TryBindField(comparison.Left, out BoundField left))
        {
            return Equality(left, EvaluateValue(comparison.Right), negate);
        }

        if (TryBindField(comparison.Right, out BoundField right))
        {
            return Equality(right, EvaluateValue(comparison.Left), negate);
        }

        object? leftValue;
        object? rightValue;
        try
        {
            leftValue = EvaluateValue(comparison.Left);
            rightValue = EvaluateValue(comparison.Right);
        }
        catch (NotSupportedException)
        {
            throw Unsupported($"equality '{comparison}'");
        }

        bool same = Equals(leftValue, rightValue);
        return same != negate ? FaroFilter.All : None;
    }

    private FaroFilter Equality(BoundField field, object? value, bool negate)
    {
        if (value is null)
        {
            // A non-nullable value-type field is never null; any other field is indexed with a null
            // marker that Filter.IsNull reads.
            if (field.Property.Type.IsValueType && Nullable.GetUnderlyingType(field.Property.Type) is null)
            {
                return negate ? FaroFilter.All : None;
            }

            FaroFilter isNull = FaroFilter.IsNull(field.Name);
            return negate ? FaroFilter.Not(isNull) : isNull;
        }

        FaroFilter result = field.Kind switch
        {
            FieldKind.Keyword or FieldKind.Text => FaroFilter.Eq(field.Name, RequireKeyword(field, value)),
            FieldKind.Bool => FaroFilter.Eq(field.Name, RequireBool(field, value)),
            FieldKind.Numeric => FaroFilter.Eq(field.Name, RequireNumber(field, value)),
            FieldKind.Tag => FaroFilter.Eq(field.Name, RequireString(field, value)),
            _ => throw Unsupported($"equality on field '{field.Name}'"),
        };

        return negate ? FaroFilter.Not(result) : result;
    }

    private FaroFilter TranslateRange(BinaryExpression comparison)
    {
        ExpressionType operation = comparison.NodeType;
        Expression valueExpression = comparison.Right;
        if (!TryBindField(comparison.Left, out BoundField field))
        {
            if (!TryBindField(comparison.Right, out field))
            {
                throw Unsupported($"range comparison '{comparison}'");
            }

            // 5 < r.Value is r.Value > 5.
            valueExpression = comparison.Left;
            operation = operation switch
            {
                ExpressionType.GreaterThan => ExpressionType.LessThan,
                ExpressionType.GreaterThanOrEqual => ExpressionType.LessThanOrEqual,
                ExpressionType.LessThan => ExpressionType.GreaterThan,
                _ => ExpressionType.GreaterThanOrEqual,
            };
        }

        if (field.Kind != FieldKind.Numeric)
        {
            throw Unsupported($"range comparison on field '{field.Name}' (only numeric fields support ranges)");
        }

        double value = RequireNumber(field, EvaluateValue(valueExpression));
        return operation switch
        {
            ExpressionType.GreaterThan => FaroFilter.Gt(field.Name, value),
            ExpressionType.GreaterThanOrEqual => FaroFilter.Ge(field.Name, value),
            ExpressionType.LessThan => FaroFilter.Lt(field.Name, value),
            ExpressionType.LessThanOrEqual => FaroFilter.Le(field.Name, value),
            _ => throw Unsupported($"range operator '{operation}'"),
        };
    }

    private FaroFilter TranslateContains(MethodCallExpression call)
    {
        if (!TryMatchContains(call, out Expression? source, out Expression? item))
        {
            throw Unsupported($"Contains call '{call}'");
        }

        // r.Tags.Contains("x")
        if (TryBindField(source, out BoundField sourceField) && sourceField.Kind is FieldKind.Tag or FieldKind.Keyword)
        {
            return FaroFilter.Eq(sourceField.Name, RequireString(sourceField, EvaluateValue(item)));
        }

        // new[] { "a", "b" }.Contains(r.Name)
        if (TryBindField(item, out BoundField itemField) && TryEvaluateCollection(source, out IEnumerable values))
        {
            return AnyOf(itemField, values);
        }

        throw Unsupported($"Contains call '{call}'");
    }

    /// <summary>r.Tags.Any(t =&gt; values.Contains(t)): the tags field holds any of the values.</summary>
    private FaroFilter TranslateAny(MethodCallExpression call)
    {
        if (call.Arguments.Count == 2 &&
            TryBindField(call.Arguments[0], out BoundField field) &&
            field.Kind == FieldKind.Tag &&
            call.Arguments[1] is LambdaExpression { Parameters: [ParameterExpression parameter] } lambda &&
            lambda.Body is MethodCallExpression body &&
            TryMatchContains(body, out Expression? source, out Expression? item) &&
            StripConvert(item) == parameter &&
            TryEvaluateCollection(source, out IEnumerable values))
        {
            return AnyOf(field, values);
        }

        throw Unsupported($"Any call '{call}'");
    }

    private FaroFilter AnyOf(BoundField field, IEnumerable values)
    {
        // A null in the list matches the records where the field is null, as in LINQ to Objects.
        bool hasNull = false;
        FaroFilter? result = null;
        if (field.Kind is FieldKind.Keyword or FieldKind.Tag)
        {
            var strings = new List<string>();
            foreach (object? value in values)
            {
                if (value is null)
                {
                    hasNull = true;
                }
                else
                {
                    strings.Add(RequireKeyword(field, value));
                }
            }

            if (strings.Count != 0)
            {
                result = FaroFilter.In(field.Name, strings.ToArray());
            }
        }
        else
        {
            foreach (object? value in values)
            {
                if (value is null)
                {
                    hasNull = true;
                    continue;
                }

                FaroFilter equality = Equality(field, value, negate: false);
                result = result is null ? equality : FaroFilter.Or(result, equality);
            }
        }

        if (hasNull)
        {
            FaroFilter isNull = Equality(field, null, negate: false);
            result = result is null ? isNull : FaroFilter.Or(result, isNull);
        }

        return result ?? None;
    }

    private FaroFilter TranslateStringEquals(MethodCallExpression call)
    {
        if (call.Object is not null && TryBindField(call.Object, out BoundField instanceField) &&
            call.Arguments.Count == 1)
        {
            return Equality(instanceField, EvaluateValue(call.Arguments[0]), false);
        }

        if (call.Object is null && call.Arguments.Count == 2)
        {
            if (TryBindField(call.Arguments[0], out BoundField firstField))
            {
                return Equality(firstField, EvaluateValue(call.Arguments[1]), false);
            }

            if (TryBindField(call.Arguments[1], out BoundField secondField))
            {
                return Equality(secondField, EvaluateValue(call.Arguments[0]), false);
            }
        }

        throw Unsupported($"string.Equals call '{call}'");
    }

    private BoundField BindField(Expression expression)
    {
        Expression stripped = StripConvert(expression);
        if (!TryBindProperty(stripped, out PropertyModel? property))
        {
            throw Unsupported($"member access '{expression}' is not a declared record property");
        }

        string field = FaroVectorDataMapping.FieldName(property);
        if (!_fields.TryGetValue(field, out FieldKind kind))
        {
            throw Unsupported($"field '{field}' is not indexed in collection '{_collectionName}'");
        }

        return new BoundField(field, kind, property);
    }

    private bool TryBindField(Expression expression, out BoundField field)
    {
        try
        {
            field = BindField(expression);
            return true;
        }
        catch (NotSupportedException)
        {
            field = default;
            return false;
        }
    }

    private static Expression StripConvert(Expression expression)
    {
        while (expression is UnaryExpression unary &&
               unary.NodeType is ExpressionType.Convert or ExpressionType.ConvertChecked)
        {
            expression = unary.Operand;
        }

        return expression;
    }

    private static object? EvaluateValue(Expression expression)
    {
        expression = StripConvert(expression);
        switch (expression)
        {
            case ConstantExpression constant:
                return constant.Value;
            case QueryParameterExpression parameter:
                return parameter.Value;
            case NewArrayExpression array when array.NodeType == ExpressionType.NewArrayInit:
                var values = new object?[array.Expressions.Count];
                for (int i = 0; i < values.Length; i++)
                {
                    values[i] = EvaluateValue(array.Expressions[i]);
                }

                return values;
            case MemberExpression member when member.Member is FieldInfo field && field.IsStatic:
                return field.GetValue(null);
            case MemberExpression member when member.Member is PropertyInfo property && property.GetMethod?.IsStatic == true:
                return property.GetValue(null);
            default:
                throw new NotSupportedException($"Faro cannot evaluate filter value expression '{expression}'");
        }
    }

    private static bool TryEvaluateCollection(Expression expression, out IEnumerable values)
    {
        try
        {
            if (EvaluateValue(expression) is IEnumerable enumerable and not string)
            {
                values = enumerable;
                return true;
            }
        }
        catch (NotSupportedException)
        {
            // Not a constant collection.
        }

        values = Array.Empty<object>();
        return false;
    }

    private string RequireKeyword(BoundField field, object value)
    {
        // Strings, and values of the property's own type (Guid fields, int/long/Guid keys).
        Type propertyType = Nullable.GetUnderlyingType(field.Property.Type) ?? field.Property.Type;
        if (value is string || value.GetType() == propertyType)
        {
            return FaroVectorDataMapping.ToKeyword(value);
        }

        throw Unsupported($"a {value.GetType().Name} value for keyword field '{field.Name}'");
    }

    private string RequireString(BoundField field, object? value) =>
        value as string ?? throw Unsupported($"a non-string value for field '{field.Name}'");

    private bool RequireBool(BoundField field, object value) =>
        value is bool flag ? flag : throw Unsupported($"a non-bool value for bool field '{field.Name}'");

    private double RequireNumber(BoundField field, object? value)
    {
        if (value is null || !FaroVectorDataMapping.IsNumericLike(value.GetType()))
        {
            throw Unsupported($"a non-numeric value for numeric field '{field.Name}'");
        }

        return FaroVectorDataMapping.ToNumber(value);
    }

    private NotSupportedException Unsupported(string detail) =>
        new($"Faro filter translation does not support {detail} in collection '{_collectionName}'");

    private readonly record struct BoundField(string Name, FieldKind Kind, PropertyModel Property);
}
