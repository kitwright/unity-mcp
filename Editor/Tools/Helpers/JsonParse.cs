// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace KitWright.Editor.Tools.Helpers
{
    // JObject.Parse/JArray.Parse turn ISO-8601-looking strings into dates, and ToString then re-renders them
    // in another format, so a text argument no longer reaches the tool as the client wrote it.
    internal static class JsonParse
    {
        public static JObject Object(string json) => Read(json, JObject.Load);

        public static JArray Array(string json) => Read(json, JArray.Load);

        public static JToken Token(string json) => Read(json, JToken.ReadFrom);

        // One top-level member without building the tree: a 1 MB result cost 100 ms or more per full parse.
        // wholeDocument also reads the rest, so text that only starts like JSON still answers null.
        public static JToken Member(string json, string name, bool wholeDocument = false)
        {
            try
            {
                using (var reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None })
                {
                    if (!reader.Read() || reader.TokenType != JsonToken.StartObject)
                        return null;
                    while (reader.Read() && reader.TokenType == JsonToken.PropertyName)
                    {
                        var found = (string)reader.Value == name;
                        if (!reader.Read())
                            return null;
                        if (!found)
                        {
                            reader.Skip();
                            continue;
                        }

                        var value = JToken.ReadFrom(reader);
                        if (!wholeDocument)
                            return value;

                        var closed = false;
                        while (reader.Read())
                        {
                            if (!closed)
                                closed = reader.Depth == 0 && reader.TokenType == JsonToken.EndObject;
                            else if (reader.TokenType != JsonToken.Comment)
                                return null;
                        }
                        return closed ? value : null;
                    }
                }
            }
            catch (JsonException)
            {
            }
            return null;
        }

        private static T Read<T>(string json, Func<JsonReader, T> load)
        {
            using (var reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None })
            {
                var result = load(reader);
                while (reader.Read())
                {
                    if (reader.TokenType != JsonToken.Comment)
                        throw new JsonReaderException(
                            $"Unexpected content after the JSON value. Path '{reader.Path}', line {reader.LineNumber}, position {reader.LinePosition}.");
                }
                return result;
            }
        }
    }
}
