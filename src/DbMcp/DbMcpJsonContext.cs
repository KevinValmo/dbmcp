using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace DbMcp;

/// <summary>Compile-time JSON metadata: Native AOT has no reflection-based serialization.</summary>
[JsonSerializable(typeof(ConnectionProfile[]))]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
internal sealed partial class DbMcpJsonContext : JsonSerializerContext;
