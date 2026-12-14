using System.Text.Json.Serialization;

namespace Lakona.ProjectSystem.Generation.Rendering.Operations;

[JsonSerializable(typeof(string[]), TypeInfoPropertyName = "StringArray")]
internal sealed partial class OperationsJsonContext : JsonSerializerContext;
