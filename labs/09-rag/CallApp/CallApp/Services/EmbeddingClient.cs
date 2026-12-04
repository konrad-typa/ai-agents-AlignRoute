using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using CallApp.Config;

namespace CallApp.Services;

public sealed class EmbeddingClient : IDisposable
{
    private const string QueryInstruction =
        "Given a search query about customer service phone calls, retrieve relevant transcript passages that answer or relate to the query";

    private readonly HttpClient _httpClient;
    private readonly string _model;
    private readonly int _expectedDimensions;

    public EmbeddingClient(AppConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.LlmApiKey))
        {
            throw new InvalidOperationException(
                "Brak klucza API w zmiennej środowiskowej LLM_API_KEY.");
        }

        _model = config.EmbeddingModel;
        _expectedDimensions = config.EmbeddingDimensions;
        _httpClient = new HttpClient
        {
            BaseAddress = new Uri(config.LlmBaseUrl.TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromSeconds(60)
        };
        _httpClient.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", config.LlmApiKey);
    }

    public async Task<float[]> EmbedQueryAsync(string query, CancellationToken ct = default)
    {
        var formatted = $"Instruct: {QueryInstruction}\nQuery: {query.Trim()}";
        var embeddings = await EmbedBatchAsync([formatted], ct);
        return embeddings[0];
    }

    public async Task<IReadOnlyList<float[]>> EmbedDocumentsAsync(
        IReadOnlyList<string> texts,
        CancellationToken ct = default)
    {
        if (texts.Count == 0)
        {
            return [];
        }

        const int batchSize = 32;
        var allEmbeddings = new List<float[]>(texts.Count);

        for (var i = 0; i < texts.Count; i += batchSize)
        {
            var slice = texts.Skip(i).Take(batchSize).ToList();
            var batchResult = await EmbedBatchAsync(slice, ct);
            allEmbeddings.AddRange(batchResult);
        }

        return allEmbeddings;
    }

    private async Task<List<float[]>> EmbedBatchAsync(
        IReadOnlyList<string> inputs,
        CancellationToken ct)
    {
        var request = new EmbeddingRequest(_model, inputs);
        using var response = await _httpClient.PostAsJsonAsync("embeddings", request, JsonOptions, ct);

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException(
                $"Błąd API embeddingów ({(int)response.StatusCode} {response.ReasonPhrase}): {body}");
        }

        var payload = await response.Content.ReadFromJsonAsync<EmbeddingResponse>(JsonOptions, ct)
            ?? throw new InvalidOperationException("Pusta odpowiedź z API embeddingów.");

        var ordered = payload.Data
            .OrderBy(d => d.Index)
            .Select(d => d.Embedding)
            .ToList();

        if (ordered.Count != inputs.Count)
        {
            throw new InvalidOperationException(
                $"Oczekiwano {inputs.Count} embeddingów, otrzymano {ordered.Count}.");
        }

        foreach (var vec in ordered)
        {
            if (vec.Length != _expectedDimensions)
            {
                throw new InvalidOperationException(
                    $"Nieoczekiwany wymiar wektora: {vec.Length} (skonfigurowano {_expectedDimensions}).");
            }
        }

        return ordered;
    }

    public void Dispose() => _httpClient.Dispose();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private sealed record EmbeddingRequest(string Model, IReadOnlyList<string> Input);

    private sealed class EmbeddingResponse
    {
        public List<EmbeddingDataItem> Data { get; set; } = [];
    }

    private sealed class EmbeddingDataItem
    {
        public int Index { get; set; }
        public float[] Embedding { get; set; } = [];
    }
}
