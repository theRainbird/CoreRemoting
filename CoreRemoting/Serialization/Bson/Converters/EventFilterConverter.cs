using System;
using System.Reflection;
using System.Runtime.Serialization;
using CoreRemoting.RemoteDelegates.EventFilters;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CoreRemoting.Serialization.Bson.Converters;

/// <summary>
/// JsonConverter for polymorphic IEventFilter serialization using the EventFilterRegistry allow-list.
/// </summary>
public class EventFilterConverter : JsonConverter
{
    private const string TypePropertyName = "$type";

    /// <inheritdoc />
    public override bool CanConvert(Type objectType)
    {
        return typeof(IEventFilter).IsAssignableFrom(objectType);
    }

    /// <inheritdoc />
    public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer)
    {
        if (value == null)
        {
            writer.WriteNull();
            return;
        }

        var type = value.GetType();
        var name = EventFilterRegistry.GetFilterName(type); // throws if not registered

        writer.WriteStartObject();
        writer.WritePropertyName(TypePropertyName);
        writer.WriteValue(name);

        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!property.CanRead || !property.CanWrite)
                continue;

            if (property.GetIndexParameters().Length > 0)
                continue;

            var propertyValue = property.GetValue(value);
            if (propertyValue == null)
                continue;

            writer.WritePropertyName(property.Name);
            serializer.Serialize(writer, propertyValue);
        }

        writer.WriteEndObject();
    }

    /// <inheritdoc />
    public override object ReadJson(JsonReader reader, Type objectType, object existingValue, JsonSerializer serializer)
    {
        if (reader.TokenType == JsonToken.Null)
            return null;

        var jo = JObject.Load(reader);

        var name = jo[TypePropertyName]?.Value<string>();
        if (name == null)
            throw new SerializationException("event filter payload has no $type discriminator");

        var type = EventFilterRegistry.GetFilterType(name); // throws if not registered

        var filter = Activator.CreateInstance(type);

        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!property.CanWrite)
                continue;

            if (!jo.TryGetValue(property.Name, out var token))
                continue;

            var propertyValue = token.ToObject(property.PropertyType, serializer);
            property.SetValue(filter, propertyValue);
        }

        return filter;
    }
}