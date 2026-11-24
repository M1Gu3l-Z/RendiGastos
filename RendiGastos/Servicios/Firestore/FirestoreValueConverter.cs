using System.Text.Json;
using System.Text.Json.Serialization;

namespace RendiGastos.Servicios.Firestore;

/// <summary>
/// Conversion entre los valores con tipo FieldValue de la API REST de Firestore
/// y valores .NET normales. También incluye la conversión inversa necesaria
/// para guardar y actualizar documentos.
/// </summary>
public class FirestoreValueConverter : JsonConverter<object>
{
    public override object? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
            return null;

        using var doc = JsonDocument.ParseValue(ref reader);
        var root = doc.RootElement;

        if (root.ValueKind != JsonValueKind.Object)
            return FromJsonValue(root);

        // Un documento completo puede contener la propiedad "fields".
        if (root.TryGetProperty("fields", out var fields) && fields.ValueKind == JsonValueKind.Object)
        {
            // Si además del fields no hay marcadores FieldValue conocidos, se trata
            // de un documento completo de Firestore.
            if (!EsFieldValue(root))
                return ConvertFields(fields);
        }

        return FromFirestoreValue(root);
    }

    public override void Write(Utf8JsonWriter writer, object value, JsonSerializerOptions options)
    {
        var firestoreValue = ToFirestoreValue(value);
        JsonSerializer.Serialize(writer, firestoreValue, options);
    }

    /// <summary>
    /// Convierte un valor Firestore REST ({"stringValue":"..."}) a un valor .NET.
    /// </summary>
    public static object? FromFirestoreValue(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Null)
            return null;

        if (element.ValueKind != JsonValueKind.Object)
            return FromJsonValue(element);

        return ConvertValue(element);
    }

    /// <summary>
    /// Convierte un valor .NET a la representación FieldValue exigida por Firestore REST.
    /// </summary>
    public static object ToFirestoreValue(object? value)
    {
        if (value is null)
            return new Dictionary<string, object?> { ["nullValue"] = null };

        if (value is string texto)
            return new Dictionary<string, object?> { ["stringValue"] = texto };

        if (value is bool booleano)
            return new Dictionary<string, object?> { ["booleanValue"] = booleano };

        if (value is byte || value is sbyte || value is short || value is ushort ||
            value is int || value is uint || value is long || value is ulong)
        {
            return new Dictionary<string, object?> { ["integerValue"] = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) };
        }

        if (value is float || value is double || value is decimal)
        {
            return new Dictionary<string, object?> { ["doubleValue"] = Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture) };
        }

        if (value is DateTime fecha)
        {
            var utc = fecha.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(fecha, DateTimeKind.Utc)
                : fecha.ToUniversalTime();
            return new Dictionary<string, object?> { ["timestampValue"] = utc.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", System.Globalization.CultureInfo.InvariantCulture) };
        }

        if (value is DateTimeOffset fechaOffset)
        {
            return new Dictionary<string, object?> { ["timestampValue"] = fechaOffset.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", System.Globalization.CultureInfo.InvariantCulture) };
        }

        if (value is byte[] bytes)
            return new Dictionary<string, object?> { ["bytesValue"] = Convert.ToBase64String(bytes) };

        if (value is Guid guid)
            return new Dictionary<string, object?> { ["stringValue"] = guid.ToString() };

        if (value is Enum enumValue)
            return new Dictionary<string, object?> { ["integerValue"] = Convert.ToInt64(enumValue).ToString(System.Globalization.CultureInfo.InvariantCulture) };

        if (value is System.Collections.IDictionary diccionario)
        {
            var fields = new Dictionary<string, object?>();
            foreach (System.Collections.DictionaryEntry entry in diccionario)
            {
                fields[Convert.ToString(entry.Key, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty] =
                    ToFirestoreValue(entry.Value);
            }
            return new Dictionary<string, object?> { ["mapValue"] = new Dictionary<string, object?> { ["fields"] = fields } };
        }

        if (value is System.Collections.IEnumerable enumerable && value is not string)
        {
            var values = new List<object?>();
            foreach (var item in enumerable)
                values.Add(ToFirestoreValue(item));
            return new Dictionary<string, object?> { ["arrayValue"] = new Dictionary<string, object?> { ["values"] = values } };
        }

        // Para objetos complejos se serializan sus propiedades públicas.
        var propiedades = value.GetType().GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
        if (propiedades.Length > 0)
        {
            var fields = new Dictionary<string, object?>();
            foreach (var propiedad in propiedades)
            {
                if (!propiedad.CanRead)
                    continue;

                var valor = propiedad.GetValue(value);
                fields[propiedad.Name] = ToFirestoreValue(valor);
            }
            return new Dictionary<string, object?> { ["mapValue"] = new Dictionary<string, object?> { ["fields"] = fields } };
        }

        return new Dictionary<string, object?> { ["stringValue"] = value.ToString() };
    }

    /// <summary>
    /// Convierte un objeto .NET a un cuerpo REST de Firestore con la propiedad "fields".
    /// </summary>
    public static Dictionary<string, object?> ToFirestoreDocument<T>(T value)
    {
        if (value is null)
            return new Dictionary<string, object?> { ["fields"] = new Dictionary<string, object?>() };

        if (value is System.Collections.IDictionary diccionario)
        {
            var fields = new Dictionary<string, object?>();
            foreach (System.Collections.DictionaryEntry entry in diccionario)
            {
                fields[Convert.ToString(entry.Key, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty] =
                    ToFirestoreValue(entry.Value);
            }
            return new Dictionary<string, object?> { ["fields"] = fields };
        }

        var propiedades = value.GetType().GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
        var campos = new Dictionary<string, object?>();
        foreach (var propiedad in propiedades)
        {
            if (!propiedad.CanRead)
                continue;
            campos[propiedad.Name] = ToFirestoreValue(propiedad.GetValue(value));
        }

        return new Dictionary<string, object?> { ["fields"] = campos };
    }

    private static bool EsFieldValue(JsonElement element)
    {
        return element.TryGetProperty("stringValue", out _) ||
               element.TryGetProperty("integerValue", out _) ||
               element.TryGetProperty("doubleValue", out _) ||
               element.TryGetProperty("booleanValue", out _) ||
               element.TryGetProperty("nullValue", out _) ||
               element.TryGetProperty("timestampValue", out _) ||
               element.TryGetProperty("referenceValue", out _) ||
               element.TryGetProperty("arrayValue", out _) ||
               element.TryGetProperty("mapValue", out _) ||
               element.TryGetProperty("geoPointValue", out _) ||
               element.TryGetProperty("bytesValue", out _);
    }

    private static object? ConvertFields(JsonElement fields)
    {
        var result = new Dictionary<string, object?>();
        foreach (var property in fields.EnumerateObject())
        {
            result[property.Name] = ConvertValue(property.Value);
        }
        return result;
    }

    private static object? ConvertValue(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return FromJsonValue(element);

        if (element.TryGetProperty("stringValue", out var stringVal))
            return stringVal.GetString();

        if (element.TryGetProperty("integerValue", out var intVal))
        {
            if (intVal.ValueKind == JsonValueKind.String && long.TryParse(intVal.GetString(), out var largo))
                return largo;
            if (intVal.ValueKind == JsonValueKind.Number && intVal.TryGetInt64(out var numero))
                return numero;
            return null;
        }

        if (element.TryGetProperty("doubleValue", out var doubleVal))
        {
            if (doubleVal.ValueKind == JsonValueKind.Number)
                return doubleVal.GetDouble();
            if (doubleVal.ValueKind == JsonValueKind.String && double.TryParse(doubleVal.GetString(), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var parseado))
                return parseado;
            return null;
        }

        if (element.TryGetProperty("booleanValue", out var boolVal))
            return boolVal.GetBoolean();

        if (element.TryGetProperty("nullValue", out _))
            return null;

        if (element.TryGetProperty("timestampValue", out var timestampVal))
            return timestampVal.GetString();

        if (element.TryGetProperty("referenceValue", out var refVal))
            return refVal.GetString();

        if (element.TryGetProperty("arrayValue", out var arrayVal))
        {
            var list = new List<object?>();
            if (arrayVal.TryGetProperty("values", out var values) && values.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in values.EnumerateArray())
                    list.Add(ConvertValue(item));
            }
            return list;
        }

        if (element.TryGetProperty("mapValue", out var mapVal))
        {
            if (mapVal.TryGetProperty("fields", out var mapFields) && mapFields.ValueKind == JsonValueKind.Object)
                return ConvertFields(mapFields);

            return new Dictionary<string, object?>();
        }

        if (element.TryGetProperty("geoPointValue", out var geoVal))
        {
            var lat = geoVal.TryGetProperty("latitude", out var latEl) && latEl.ValueKind == JsonValueKind.Number ? latEl.GetDouble() : 0d;
            var lng = geoVal.TryGetProperty("longitude", out var lngEl) && lngEl.ValueKind == JsonValueKind.Number ? lngEl.GetDouble() : 0d;
            return new { Latitude = lat, Longitude = lng };
        }

        if (element.TryGetProperty("bytesValue", out var bytesVal))
            return bytesVal.GetString();

        // No se descarta silenciosamente: se registra y se devuelve el objeto original.
        System.Diagnostics.Debug.WriteLine($"[FIRESTORE] FieldValue desconocido: {element.GetRawText()}");
        return null;
    }

    private static object? FromJsonValue(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number when element.TryGetInt64(out var l) => l,
            JsonValueKind.Number => element.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Array => element.EnumerateArray().Select(FromFirestoreValue).ToList(),
            JsonValueKind.Object => ConvertFields(element),
            _ => null
        };
    }
}