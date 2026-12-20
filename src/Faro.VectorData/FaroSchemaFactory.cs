using Faro.Payload;
using Microsoft.Extensions.VectorData.ProviderServices;

namespace Faro.VectorData;

/// <summary>
/// Translates the abstractions' record model into the delegate-based (AOT-safe) Faro payload
/// schema over <see cref="FaroStoredRecord"/>. Views of the same schema (POCO or dynamic) produce
/// the same fields, in the same order, as earlier versions of the connector.
/// </summary>
internal static class FaroSchemaFactory
{
    public static PayloadSchema<FaroStoredRecord> Create(CollectionModel model, string collectionName)
    {
        var schema = new PayloadSchema<FaroStoredRecord>();

        foreach (DataPropertyModel property in model.DataProperties)
        {
            string name = FaroVectorDataMapping.FieldName(property);
            if (property.IsFullTextIndexed)
            {
                schema.FullText(name, record => record.Get(name) as string ?? string.Empty);
                continue;
            }

            if (!property.IsIndexed)
            {
                continue;
            }

            FieldKind kind = FaroVectorDataMapping.FieldKindFor(property.Type);
            switch (kind)
            {
                // A null property value is indexed as null (FieldValue.IsNull), so r => r.Prop == null
                // can be answered and null never equals a default such as 0, false or "".
                case FieldKind.Keyword:
                    schema.Keyword(name, record => record.Get(name) is { } value
                        ? FaroVectorDataMapping.ToKeyword(value)
                        : null);
                    break;
                case FieldKind.Numeric:
                    schema.Numeric(name, record => record.Get(name) is { } value
                        ? FaroVectorDataMapping.ToNumber(value)
                        : (double?)null);
                    break;
                case FieldKind.Bool:
                    schema.Bool(name, record => record.Get(name) is bool value ? value : (bool?)null);
                    break;
                case FieldKind.Tag:
                    schema.Tags(name, record => record.Get(name) as IEnumerable<string>);
                    break;
                default:
                    throw FaroVectorDataMapping.Unsupported(collectionName, $"field kind '{kind}'");
            }
        }

        // Keys are stored separately by Faro but are also exposed as an indexed keyword field so
        // filters such as r => r.Id == "abc" can be translated and evaluated by the payload index.
        foreach (KeyPropertyModel property in model.KeyProperties)
        {
            string name = FaroVectorDataMapping.FieldName(property);
            if (schema.FieldNames.Contains(name))
            {
                continue;
            }

            schema.Keyword(name, record => FaroVectorDataMapping.ToKeyword(record.Get(name)));
        }

        if (schema.FieldNames.Count == 0)
        {
            throw FaroVectorDataMapping.Unsupported(
                collectionName, "a record with no indexed data, full-text or key field");
        }

        return schema;
    }
}
