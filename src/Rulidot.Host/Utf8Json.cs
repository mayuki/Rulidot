using System.Globalization;
using System.Text.Json;

namespace Rulidot.Host;

/// <summary>Reads a value of JSON, the reader on its first token (an object's start, a string).</summary>
internal delegate T JsonValueReader<out T>(ref Utf8JsonReader reader);

/// <summary>A value that reads itself from JSON and writes itself as JSON (<see cref="Utf8Json"/>).</summary>
internal interface IJsonValue<TSelf> where TSelf : IJsonValue<TSelf>
{
    /// <summary>The value the reader is on (its first token), with the reader left on its last.</summary>
    static abstract TSelf ReadJson(ref Utf8JsonReader reader);

    void WriteJson(Utf8JsonWriter writer);
}

/// <summary>
/// The JSON that Rulidot reads and writes (the store's files, the helper's messages, an image's manifests and config,
/// the registries' answers), read with <see cref="Utf8JsonReader"/> and written with <see cref="Utf8JsonWriter"/> by
/// code of each type's own. System.Text.Json's serializer makes a contract of each type that a process reads or
/// writes, and compiled ahead of time it looks for the type's attributes and makes the type's converter by
/// reflection: some 5 ms of a container's start, in each of its two processes. These read what the serializer read
/// (properties it does not know are skipped, a UTF-8 byte order mark is passed over, what is not of a property's
/// type is a <see cref="JsonException"/>) and write what it wrote: a property that is null is left out, and the
/// writer's encoder is the serializer's.
/// </summary>
internal static class Utf8Json
{
    private static ReadOnlySpan<byte> ByteOrderMark => [0xEF, 0xBB, 0xBF];

    /// <summary>A document's value, read whole: nothing but white space and comments may follow it.</summary>
    public static T Parse<T>(ReadOnlySpan<byte> json, JsonValueReader<T> read, JsonReaderOptions options = default)
    {
        if (json.StartsWith(ByteOrderMark)) json = json[ByteOrderMark.Length..];
        var reader = new Utf8JsonReader(json, options);
        reader.Next();
        T value = read(ref reader);
        if (reader.Read()) throw new JsonException($"more than one value in the JSON (at byte {reader.TokenStartIndex})");
        return value;
    }

    /// <summary>A document of <typeparamref name="T"/>, read whole; null when it is <c>null</c>.</summary>
    public static T? Parse<T>(ReadOnlySpan<byte> json, JsonReaderOptions options = default) where T : class, IJsonValue<T>
        => Parse(json, static (ref Utf8JsonReader reader) => reader.TokenType == JsonTokenType.Null ? null : T.ReadJson(ref reader), options);

    /// <summary>The value as a document, in UTF-8.</summary>
    public static byte[] ToUtf8Bytes<T>(T value, bool indented = false) where T : IJsonValue<T>
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = indented }))
            value.WriteJson(writer);
        return buffer.WrittenSpan.ToArray();
    }

    extension(ref Utf8JsonReader reader)
    {
        /// <summary>Moves to the next token, which a document read whole has, or it is cut short.</summary>
        public void Next()
        {
            if (!reader.Read()) throw new JsonException("the JSON ends inside a value");
        }

        /// <summary>
        /// On an object's start or a property's value: true with the reader on the next property's name, false on the
        /// object's end. A name is compared with <see cref="Utf8JsonReader.ValueTextEquals(ReadOnlySpan{byte})"/>, then
        /// its value read with one of the <c>Read</c> methods, or passed over with <c>SkipValue</c>.
        /// </summary>
        public bool NextProperty()
        {
            reader.Next();
            return reader.TokenType == JsonTokenType.PropertyName;
        }

        /// <summary>On an array's start or an element's last token: true with the reader on the next element, false on the array's end.</summary>
        public bool NextElement()
        {
            reader.Next();
            return reader.TokenType != JsonTokenType.EndArray;
        }

        /// <summary>That the reader is on an object's start.</summary>
        public void ExpectObject()
        {
            if (reader.TokenType != JsonTokenType.StartObject) throw reader.NotA("an object");
        }

        /// <summary>The property the reader is on is this one, whatever the case of its letters.</summary>
        public bool NameIsIgnoringCase(string name) => string.Equals(reader.GetString(), name, StringComparison.OrdinalIgnoreCase);

        /// <summary>On a property's name: passes over its value.</summary>
        public void SkipValue()
        {
            reader.Next();
            reader.Skip();
        }

        /// <summary>On a property's name: its value, a string or null.</summary>
        public string? ReadString()
        {
            reader.Next();
            return reader.GetStringOrNull();
        }

        /// <summary>The string or null the reader is on.</summary>
        public string? GetStringOrNull() => reader.TokenType switch
        {
            JsonTokenType.String => reader.GetString(),
            JsonTokenType.Null => null,
            _ => throw reader.NotA("a string"),
        };

        public bool ReadBoolean()
        {
            reader.Next();
            return Boolean(ref reader);
        }

        public bool? ReadBooleanOrNull()
        {
            reader.Next();
            return reader.TokenType == JsonTokenType.Null ? null : Boolean(ref reader);
        }

        public int ReadInt32()
        {
            reader.Next();
            return Int32(ref reader);
        }

        public int? ReadInt32OrNull()
        {
            reader.Next();
            return reader.TokenType == JsonTokenType.Null ? null : Int32(ref reader);
        }

        public long ReadInt64()
        {
            reader.Next();
            return Int64(ref reader);
        }

        public long? ReadInt64OrNull()
        {
            reader.Next();
            return reader.TokenType == JsonTokenType.Null ? null : Int64(ref reader);
        }

        public double? ReadDoubleOrNull()
        {
            reader.Next();
            return reader.TokenType == JsonTokenType.Null ? null
                : reader.TokenType == JsonTokenType.Number && reader.TryGetDouble(out double value) ? value : throw reader.NotA("a number");
        }

        public DateTimeOffset ReadDateTimeOffset()
        {
            reader.Next();
            return Time(ref reader);
        }

        public DateTimeOffset? ReadDateTimeOffsetOrNull()
        {
            reader.Next();
            return reader.TokenType == JsonTokenType.Null ? null : Time(ref reader);
        }

        /// <summary>A time span as the serializer wrote it, in the invariant "c" format ([-][d.]hh:mm:ss[.fffffff]).</summary>
        public TimeSpan? ReadTimeSpanOrNull()
        {
            reader.Next();
            if (reader.TokenType == JsonTokenType.Null) return null;
            return reader.TokenType == JsonTokenType.String && TimeSpan.TryParseExact(reader.GetString(), "c", CultureInfo.InvariantCulture, out var value)
                ? value : throw reader.NotA("a time span (d.hh:mm:ss.fffffff)");
        }

        /// <summary>On a property's name: its value, an array of strings, or null.</summary>
        public List<string>? ReadStrings() => reader.ReadList(static (ref Utf8JsonReader item) => item.GetStringOrNull()!);

        /// <summary>On a property's name: its value, an object of strings, or null.</summary>
        public Dictionary<string, string>? ReadStringDictionary() => reader.ReadDictionary(static (ref Utf8JsonReader item) => item.GetStringOrNull()!);

        /// <summary>On a property's name: its value, an array, or null.</summary>
        public List<T>? ReadList<T>(JsonValueReader<T> item)
        {
            reader.Next();
            if (reader.TokenType == JsonTokenType.Null) return null;
            if (reader.TokenType != JsonTokenType.StartArray) throw reader.NotA("an array");
            var list = new List<T>();
            while (reader.NextElement()) list.Add(item(ref reader));
            return list;
        }

        /// <summary>On a property's name: its value, an array of values that read themselves, or null.</summary>
        public List<T>? ReadList<T>() where T : IJsonValue<T> => reader.ReadList(static (ref Utf8JsonReader item) => T.ReadJson(ref item));

        /// <summary>On a property's name: its value, an object whose properties are the dictionary's keys, or null.</summary>
        public Dictionary<string, T>? ReadDictionary<T>(JsonValueReader<T> value)
        {
            reader.Next();
            if (reader.TokenType == JsonTokenType.Null) return null;
            reader.ExpectObject();
            var dictionary = new Dictionary<string, T>();
            while (reader.NextProperty())
            {
                string key = reader.GetString()!;
                reader.Next();
                dictionary[key] = value(ref reader);
            }
            return dictionary;
        }

        /// <summary>On a property's name: its value, an object, or null.</summary>
        public T? ReadObject<T>(JsonValueReader<T> read) where T : class
        {
            reader.Next();
            return reader.TokenType == JsonTokenType.Null ? null : read(ref reader);
        }

        /// <summary>On a property's name: its value, an object of a type that reads itself, or null.</summary>
        public T? ReadObject<T>() where T : class, IJsonValue<T>
        {
            reader.Next();
            return reader.TokenType == JsonTokenType.Null ? null : T.ReadJson(ref reader);
        }

        /// <summary>The exception for a value that is not of the type its property is.</summary>
        public JsonException NotA(string what)
            => new($"{what} was expected, not {reader.TokenType} (at byte {reader.TokenStartIndex})");
    }

    private static bool Boolean(ref Utf8JsonReader reader) => reader.TokenType switch
    {
        JsonTokenType.True => true,
        JsonTokenType.False => false,
        _ => throw reader.NotA("true or false"),
    };

    private static int Int32(ref Utf8JsonReader reader)
        => reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int value) ? value : throw reader.NotA("a 32-bit integer");

    private static long Int64(ref Utf8JsonReader reader)
        => reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out long value) ? value : throw reader.NotA("a 64-bit integer");

    private static DateTimeOffset Time(ref Utf8JsonReader reader)
        => reader.TokenType == JsonTokenType.String && reader.TryGetDateTimeOffset(out var value) ? value : throw reader.NotA("a time (ISO 8601)");

    extension(Utf8JsonWriter writer)
    {
        /// <summary>The property, unless it is null (as the serializer left out what is null).</summary>
        public void WriteStringUnlessNull(ReadOnlySpan<byte> name, string? value)
        {
            if (value is not null) writer.WriteString(name, value);
        }

        public void WriteNumberUnlessNull(ReadOnlySpan<byte> name, int? value)
        {
            if (value is { } number) writer.WriteNumber(name, number);
        }

        public void WriteNumberUnlessNull(ReadOnlySpan<byte> name, long? value)
        {
            if (value is { } number) writer.WriteNumber(name, number);
        }

        public void WriteNumberUnlessNull(ReadOnlySpan<byte> name, double? value)
        {
            if (value is { } number) writer.WriteNumber(name, number);
        }

        public void WriteStringUnlessNull(ReadOnlySpan<byte> name, DateTimeOffset? value)
        {
            if (value is { } time) writer.WriteString(name, time);
        }

        /// <summary>A time span as the serializer wrote it, in the invariant "c" format.</summary>
        public void WriteStringUnlessNull(ReadOnlySpan<byte> name, TimeSpan? value)
        {
            if (value is { } span) writer.WriteString(name, span.ToString("c", CultureInfo.InvariantCulture));
        }

        /// <summary>An array of strings, unless it is null.</summary>
        public void WriteStrings(ReadOnlySpan<byte> name, IEnumerable<string?>? values)
        {
            if (values is null) return;
            writer.WriteStartArray(name);
            foreach (string? value in values) writer.WriteStringValue(value);
            writer.WriteEndArray();
        }

        /// <summary>An object of strings, unless it is null.</summary>
        public void WriteStringDictionary(ReadOnlySpan<byte> name, IEnumerable<KeyValuePair<string, string>>? values)
        {
            if (values is null) return;
            writer.WriteStartObject(name);
            foreach (var (key, value) in values) writer.WriteString(key, value);
            writer.WriteEndObject();
        }

        /// <summary>An array, unless it is null.</summary>
        public void WriteList<T>(ReadOnlySpan<byte> name, IEnumerable<T>? items, Action<Utf8JsonWriter, T> write)
        {
            if (items is null) return;
            writer.WriteStartArray(name);
            foreach (var item in items) write(writer, item);
            writer.WriteEndArray();
        }

        /// <summary>An array of values that write themselves, unless it is null.</summary>
        public void WriteList<T>(ReadOnlySpan<byte> name, IEnumerable<T>? items) where T : IJsonValue<T>
        {
            if (items is null) return;
            writer.WriteStartArray(name);
            foreach (var item in items) item.WriteJson(writer);
            writer.WriteEndArray();
        }

        /// <summary>An object whose properties are the dictionary's keys, unless it is null.</summary>
        public void WriteDictionary<T>(ReadOnlySpan<byte> name, IEnumerable<KeyValuePair<string, T>>? items, Action<Utf8JsonWriter, T> write)
        {
            if (items is null) return;
            writer.WriteStartObject(name);
            foreach (var (key, value) in items)
            {
                writer.WritePropertyName(key);
                write(writer, value);
            }
            writer.WriteEndObject();
        }

        /// <summary>A property whose value writes itself, unless it is null.</summary>
        public void WriteObject<T>(ReadOnlySpan<byte> name, T? value) where T : class, IJsonValue<T>
        {
            if (value is null) return;
            writer.WritePropertyName(name);
            value.WriteJson(writer);
        }

        /// <summary>A property whose value <paramref name="write"/> writes, unless it is null.</summary>
        public void WriteObject<T>(ReadOnlySpan<byte> name, T? value, Action<Utf8JsonWriter, T> write) where T : class
        {
            if (value is null) return;
            writer.WritePropertyName(name);
            write(writer, value);
        }
    }
}
