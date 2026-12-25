// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using BabyKusto.Cli.Sources;

namespace BabyKusto.Cli;

internal sealed record ResultColumn(string Name, string Type);

/// <summary>One statement's output. Cells are null, string, long, int, double, bool, JsonNode (see <see cref="Output.Cell"/>).</summary>
internal sealed record QueryResult(ResultColumn[] Columns, List<object?[]> Rows, int RowCount, bool Truncated);

internal sealed record InputSummary(string Source, long RowsRead, bool ReadToEnd, string? LimitReached, Dictionary<string, object?>? Metadata);
internal sealed record CompactInput(long RowsRead, bool ReadToEnd, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LimitReached);
internal sealed record CompactResult(string[] Columns, List<object?[]> Rows, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Truncated);

/// <summary>
/// Source-generated (reflection-free) metadata for everything a query call reads or writes. Polymorphic
/// <c>object</c> values (cells, source metadata) resolve through the primitive registrations here.
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(WorkerRequest))]
[JsonSerializable(typeof(CompactResult[]))]
[JsonSerializable(typeof(Dictionary<string, CompactInput>))]
[JsonSerializable(typeof(QueryResult))]
[JsonSerializable(typeof(ResultColumn[]))]
[JsonSerializable(typeof(List<object?[]>))]
[JsonSerializable(typeof(List<QueryResult>))]
[JsonSerializable(typeof(Dictionary<string, object?>))]
[JsonSerializable(typeof(Dictionary<string, InputSummary>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(Dictionary<string, long>))]
[JsonSerializable(typeof(Dictionary<string, string[]>))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(object[]))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(DateTime))]
[JsonSerializable(typeof(TimeSpan))]
[JsonSerializable(typeof(JsonNode))]
[JsonSerializable(typeof(JsonElement))]
internal sealed partial class WebJsonContext : JsonSerializerContext;

/// <summary>Session manifests and snapshot schemas keep their original (PascalCase / as-declared) property names.</summary>
[JsonSerializable(typeof(Dictionary<string, SessionTable>))]
[JsonSerializable(typeof(ColumnDef[]))]
[JsonSerializable(typeof(Dictionary<string, object?>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(DateTime))]
[JsonSerializable(typeof(JsonNode))]
[JsonSerializable(typeof(JsonElement))]
internal sealed partial class ManifestJsonContext : JsonSerializerContext;
