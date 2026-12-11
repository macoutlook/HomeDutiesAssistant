using System.Text;
using System.Text.Json;
using HomeDutiesAssistant.Configuration;
using HomeDutiesAssistant.Services.Converters;
using Microsoft.Extensions.Options;
using Microsoft.ML.OnnxRuntimeGenAI;

namespace HomeDutiesAssistant.Infrastructure;

// Runs (ONNX model) locally to turn extracted bill text into a Duty.
// The model is multi-GB, so it is loaded once (singleton);
// generation is serialized because a Generator is not thread-safe.
public sealed class BillExtractor : IDisposable
{
    private const string SystemPrompt = """
                                        You extract a household bill into JSON. Return ONLY a JSON object with the keys:
                                        category, title, provider, amount, currency, dueDate, frequency, notes.
                                        amount is the TOTAL amount due for the whole bill (the grand total / "do zapłaty" /
                                        "razem" / "suma"), NOT a single line item, sub-charge, or per-unit price.
                                        amount is a JSON number, NOT a string: no quotes, no currency symbol or code,
                                        no thousands separators, and a dot as the decimal separator
                                        (e.g. "1 517,11 zł" -> 1517.11, "$1,234.56" -> 1234.56).
                                        category and title describe the ENTIRE bill (its type and billing period), NOT one
                                        line item from it.
                                        currency is the 3-letter ISO 4217 code — normalize any symbol or local spelling to it
                                        (e.g. "zł"/"Zł" -> "PLN", "€" -> "EUR", "$" -> "USD").
                                        dueDate is YYYY-MM-DD; use null when a value is unknown.
                                        """;

    private readonly Model _model;
    private readonly Tokenizer _tokenizer;
    private readonly GeneratorParams _generatorParams;

    private readonly JsonSerializerOptions _serializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new DueDateJsonConverter() },
    };

    public BillExtractor(IOptions<OnnxOptions> options)
    {
        _model = new Model(ResolveModelPath(options.Value.ModelPath));
        _tokenizer = new Tokenizer(_model);
        _generatorParams = new GeneratorParams(_model);
        _generatorParams.SetSearchOption("max_length", options.Value.MaxLength);
        _generatorParams.SetSearchOption("temperature", 0.0);
    }

    public async Task<Models.Duty> ExtractAsync(string billText, CancellationToken ct = default)
    {
        var output = await GenerateAsync(billText, ct);
        return ParseFields(output);
    }

    private async Task<string> GenerateAsync(string billText, CancellationToken ct)
    {
        var prompt = $"<|system|>\n{SystemPrompt}<|end|>\n<|user|>\n{billText}<|end|>\n<|assistant|>\n";

        return await Task.Run(() =>
        {
            using var sequences = _tokenizer.Encode(prompt);

            using var generator = new Generator(_model, _generatorParams);
            generator.AppendTokenSequences(sequences);

            using var stream = _tokenizer.CreateStream();
            var builder = new StringBuilder();
            while (!generator.IsDone())
            {
                ct.ThrowIfCancellationRequested();
                generator.GenerateNextToken();
                builder.Append(stream.Decode(generator.GetSequence(0)[^1]));
            }

            return builder.ToString();
        }, ct);
    }

    private static string ResolveModelPath(string configured)
    {
        if (string.IsNullOrWhiteSpace(configured))
            throw new InvalidOperationException("Onnx:ModelPath is not configured.");
        if (Path.IsPathRooted(configured))
            return configured;

        var root = FindSolutionRoot() ?? AppContext.BaseDirectory;
        return Path.GetFullPath(Path.Combine(root, configured));
    }

    // Walk up from the assembly location (stable regardless of CWD) to the
    // nearest directory containing a .sln file.
    private static string? FindSolutionRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (dir.EnumerateFiles("*.sln").Any())
                return dir.FullName;
        return null;
    }

    private Models.Duty ParseFields(string output)
    {
        var start = output.IndexOf('{');
        var end = output.LastIndexOf('}');
        if (start < 0)
            throw new InvalidOperationException("The model did not return JSON.");

        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(output[start..end]));
        var bill = JsonSerializer.Deserialize<ExtractedBill>(ref reader, _serializerOptions)
                   ?? throw new InvalidOperationException("The model did not return JSON.");

        return new Models.Duty
        {
            Category = bill.Category ?? "",
            Title = bill.Title ?? "",
            Provider = bill.Provider,
            // Parsed here, not by a converter: the number format depends on the currency.
            Amount = AmountParser.Parse(bill.Amount, bill.Currency),
            Currency = bill.Currency,
            DueDate = bill.DueDate,
            Frequency = bill.Frequency,
            Notes = bill.Notes,
        };
    }

    // The model's raw answer. Amount stays a JsonElement because the model sometimes
    // writes it as a string ("1 517,11") instead of a JSON number.
    private sealed record ExtractedBill(
        string? Category,
        string? Title,
        string? Provider,
        JsonElement Amount,
        string? Currency,
        DateOnly? DueDate,
        string? Frequency,
        string? Notes);

    public void Dispose()
    {
        _tokenizer.Dispose();
        _model.Dispose();
        _generatorParams.Dispose();
    }
}