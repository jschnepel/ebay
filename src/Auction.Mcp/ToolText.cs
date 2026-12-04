using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Auction.Mcp;

/// <summary>
/// Tool results as compact JSON a small model reads well (ADR-0006): every <c>…Cents</c> number gains a sibling with
/// its dollar text, nesting past <see cref="MaxDepth"/> becomes "…", and text past <see cref="MaxCharacters"/> is cut
/// with a marker, after a page's <c>nextCursor</c>, which is written first. The walk uses an explicit stack, not recursion (ADR-0007 rule 1).
/// </summary>
internal static class ToolText
{
    public const int MaxCharacters = 8_000;
    public const int MaxDepth = 16;
    public const string TruncatedMarker = "…[truncated: ask for fewer items or a narrower filter]";

    private const string CentsSuffix = "Cents";
    private const string CursorName = "nextCursor";

    // Far beyond any 20-item page; a walk that reaches it is cut like an over-long text.
    private const int MaxSteps = 200_000;

    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Render<T>(T value) => Render(JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web));

    public static string Render(JsonElement value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        bool complete;
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            complete = Walk(value, writer);
            writer.Flush();
        }

        var text = Encoding.UTF8.GetString(buffer.WrittenSpan);
        return !complete || text.Length > MaxCharacters
            ? string.Concat(text.AsSpan(0, Math.Min(text.Length, MaxCharacters)), TruncatedMarker)
            : text;
    }

    private static bool Walk(JsonElement root, Utf8JsonWriter writer)
    {
        var work = new Stack<Step>();
        work.Push(Step.Value(root, 1, null));
        for (var steps = 0; steps < MaxSteps; steps++)
        {
            if (!work.TryPop(out var step))
            {
                return true;
            }

            if (step.Name is not null)
            {
                writer.WritePropertyName(step.Name);
            }

            switch (step.Kind)
            {
                case StepKind.EndObject:
                    writer.WriteEndObject();
                    break;
                case StepKind.EndArray:
                    writer.WriteEndArray();
                    break;
                case StepKind.Dollars:
                    writer.WriteStringValue(Dollars(step.Element.GetInt64()));
                    break;
                default:
                    Open(step, writer, work);
                    break;
            }
        }

        return work.Count == 0;
    }

    private static void Open(Step step, Utf8JsonWriter writer, Stack<Step> work)
    {
        var element = step.Element;
        if (step.Depth > MaxDepth)
        {
            writer.WriteStringValue("…");
        }
        else if (element.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            work.Push(Step.End(StepKind.EndObject));
            // Pushed last-first so they pop in document order, each followed by its dollar sibling, except that a
            // page's cursor goes first: a page cut short must still say where the rest starts.
            foreach (var property in element.EnumerateObject().OrderBy(p => p.NameEquals(CursorName) ? 0 : 1).Reverse())
            {
                if (IsCents(property))
                {
                    work.Push(new Step(StepKind.Dollars, property.Value, step.Depth + 1, property.Name[..^CentsSuffix.Length]));
                }

                work.Push(Step.Value(property.Value, step.Depth + 1, property.Name));
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            writer.WriteStartArray();
            work.Push(Step.End(StepKind.EndArray));
            foreach (var item in element.EnumerateArray().Reverse())
            {
                work.Push(Step.Value(item, step.Depth + 1, null));
            }
        }
        else
        {
            element.WriteTo(writer);
        }
    }

    private static bool IsCents(JsonProperty property) =>
        property.Name.Length > CentsSuffix.Length
        && property.Name.EndsWith(CentsSuffix, StringComparison.Ordinal)
        && property.Value.ValueKind == JsonValueKind.Number
        && property.Value.TryGetInt64(out _);

    // As the site shows prices: "$12.34".
    private static string Dollars(long cents) =>
        "$" + (cents / 100m).ToString("0.00", CultureInfo.InvariantCulture); // display-only: formatting, never arithmetic

    private enum StepKind
    {
        Value,
        EndObject,
        EndArray,
        Dollars,
    }

    private readonly record struct Step(StepKind Kind, JsonElement Element, int Depth, string? Name)
    {
        public static Step Value(JsonElement element, int depth, string? name) => new(StepKind.Value, element, depth, name);

        public static Step End(StepKind kind) => new(kind, default, 0, null);
    }
}
