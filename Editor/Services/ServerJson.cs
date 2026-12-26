// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Globalization;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace KitWright.Editor
{
    /// <summary>
    /// The server's own JSON. A project's JsonConvert.DefaultSettings applies to JsonConvert, FromObject and ToObject
    /// even when settings are passed, and would rewrite every answer; JsonSerializer.Create does not read it.
    /// </summary>
    internal static class ServerJson
    {
        private static JsonSerializer New() => JsonSerializer.Create();

        public static string Serialize(object value, Formatting formatting = Formatting.None)
        {
            var serializer = New();
            serializer.Formatting = formatting;
            var text = new StringWriter(CultureInfo.InvariantCulture);
            using (var writer = new JsonTextWriter(text) { Formatting = formatting })
                serializer.Serialize(writer, value);
            return text.ToString();
        }

        public static T Deserialize<T>(string json)
        {
            var serializer = New();
            serializer.CheckAdditionalContent = true;
            using (var reader = new JsonTextReader(new StringReader(json)))
                return serializer.Deserialize<T>(reader);
        }

        public static JObject ObjectFrom(object value) => JObject.FromObject(value, New());

        public static JToken TokenFrom(object value) => JToken.FromObject(value, New());

        public static T To<T>(this JToken token) => token.ToObject<T>(New());

        public static object To(this JToken token, Type type) => token.ToObject(type, New());
    }
}
