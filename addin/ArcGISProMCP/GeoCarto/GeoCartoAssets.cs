using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;

namespace ArcGISProMCP.GeoCarto
{
    /// <summary>
    /// Loads the embedded GeoCarto JSON preset assets shipped in the add-in
    /// (logical resource names <c>geocarto/geocarto_pro/assets/&lt;file&gt;</c>).
    /// Callers get a fresh deep clone they may mutate freely.
    /// </summary>
    internal static class GeoCartoAssets
    {
        private static readonly object Gate = new object();
        private static readonly Dictionary<string, JsonNode> Cache =
            new Dictionary<string, JsonNode>(StringComparer.OrdinalIgnoreCase);

        public static JsonNode LoadNode(string fileName)
        {
            lock (Gate)
            {
                if (Cache.TryGetValue(fileName, out var cached))
                    return JsonNode.Parse(cached.ToJsonString());
            }
            var resource = "geocarto/geocarto_pro/assets/" + fileName;
            var assembly = typeof(GeoCartoAssets).Assembly;
            using (var stream = assembly.GetManifestResourceStream(resource))
            {
                if (stream == null)
                    throw new InvalidOperationException("Embedded GeoCarto asset not found: " + resource);
                string text;
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                    text = reader.ReadToEnd();
                var node = JsonNode.Parse(text)
                    ?? throw new InvalidOperationException("Embedded asset is empty: " + resource);
                lock (Gate)
                {
                    Cache[fileName] = JsonNode.Parse(text);
                }
                return node;
            }
        }

        public static JsonObject LoadObject(string fileName)
        {
            return LoadNode(fileName) as JsonObject
                ?? throw new InvalidOperationException("Embedded asset is not a JSON object: " + fileName);
        }

        public static JsonNode Clone(JsonNode node)
        {
            return node == null ? null : JsonNode.Parse(node.ToJsonString());
        }
    }
}
