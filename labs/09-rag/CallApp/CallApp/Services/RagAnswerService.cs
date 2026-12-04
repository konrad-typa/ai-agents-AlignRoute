using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CallApp.Config;
using CallApp.Models;

namespace CallApp.Services;

public sealed class RagAnswerService : IDisposable
{
    private const string SystemPrompt = """
        Jesteś asystentem analizującym transkrypcje rozmów telefonicznych z klientami.
        Odpowiadaj po polsku, zwięźle i konkretnie, WYŁĄCZNIE na podstawie dostarczonych poniżej rozmów.

        Zasady:
        1. Opieraj się tylko na faktach zawartych w przekazanych transkrypcjach. Nie zgaduj i nie dopowiadaj informacji spoza kontekstu.
        2. Przy każdym fakcie podawaj źródło w nawiasie kwadratowym, np. [R001, 2026-11-02, Alfa Meble] albo [R006, 2026-11-09, Klient nieznany].
        3. Jeśli w rozmowach występuje numer nieprzypisany do klienta, wyraźnie zaznacz, że klient jest nieznany (możesz podać numer telefonu).
        4. Jeśli pytanie dotyczy kilku rozmów (np. chronologii sprawy w różnych datach), uwzględnij je wszystkie w logicznej kolejności.
        5. Jeśli w dostarczonych rozmowach brakuje informacji potrzebnych do odpowiedzi na pytanie (lub na jego część), napisz wprost: "W znalezionych rozmowach brakuje informacji na ten temat." i wskaż, czego brakuje.
        """;

    private readonly HttpClient _httpClient;
    private readonly string _model;

    public RagAnswerService(AppConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.LlmApiKey))
        {
            throw new InvalidOperationException(
                "Brak klucza API w zmiennej środowiskowej LLM_API_KEY.");
        }

        _model = config.ChatModel;
        _httpClient = new HttpClient
        {
            BaseAddress = new Uri(config.LlmBaseUrl.TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromSeconds(90)
        };
        _httpClient.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", config.LlmApiKey);
    }

    public async Task<RagAnswer> AnswerAsync(
        string question,
        IReadOnlyList<SearchResult> sources,
        CancellationToken ct = default)
    {
        if (sources.Count == 0)
        {
            return new RagAnswer(
                Question: question,
                Answer: "W bazie rozmów nie znaleziono żadnych pasujących transkrypcji — brak informacji pozwalających odpowiedzieć na to pytanie.",
                Sources: sources,
                UsedLlm: false);
        }

        var userPrompt = BuildUserPrompt(question, sources);
        var request = new ChatCompletionRequest(
            Model: _model,
            Messages:
            [
                new ChatMessage("system", SystemPrompt),
                new ChatMessage("user", userPrompt)
            ],
            Temperature: 0.1,
            MaxTokens: 700);

        using var response = await _httpClient.PostAsJsonAsync("chat/completions", request, JsonOptions, ct);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException(
                $"Błąd API czatu ({(int)response.StatusCode} {response.ReasonPhrase}): {body}");
        }

        var payload = await response.Content.ReadFromJsonAsync<ChatCompletionResponse>(JsonOptions, ct)
            ?? throw new InvalidOperationException("Pusta odpowiedź z API czatu.");

        var answerText = payload.Choices.FirstOrDefault()?.Message?.Content?.Trim();
        if (string.IsNullOrWhiteSpace(answerText))
        {
            throw new InvalidOperationException("Model nie zwrócił treści odpowiedzi.");
        }

        return new RagAnswer(
            Question: question,
            Answer: answerText,
            Sources: sources,
            UsedLlm: true);
    }

    private static string BuildUserPrompt(string question, IReadOnlyList<SearchResult> sources)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Pytanie użytkownika: {question}");
        sb.AppendLine();
        sb.AppendLine("Wyszukane rozmowy (posortowane wg trafności):");

        foreach (var s in sources)
        {
            // Dla krótkich transkrypcji przekazujemy całość, a dla długich dopasowany fragment.
            var text = s.FullTranscript.Length <= 2000 ? s.FullTranscript : s.Fragment;
            sb.AppendLine();
            sb.AppendLine($"--- Źródło: {s.CallId} | Data: {s.CallDate:yyyy-MM-dd} | Klient: {s.DisplayClient} | Telefon: {s.RawPhone} ({s.NormalizedPhone}) ---");
            sb.AppendLine(text);
        }

        sb.AppendLine();
        sb.AppendLine("Udziel odpowiedzi na pytanie użytkownika na podstawie powyższych rozmów i wskaż źródła.");
        return sb.ToString();
    }

    public void Dispose() => _httpClient.Dispose();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private sealed record ChatCompletionRequest(
        string Model,
        IReadOnlyList<ChatMessage> Messages,
        double Temperature,
        int MaxTokens);

    private sealed record ChatMessage(string Role, string Content);

    private sealed class ChatCompletionResponse
    {
        public List<ChatChoice> Choices { get; set; } = [];
    }

    private sealed class ChatChoice
    {
        public ChatMessage? Message { get; set; }
    }
}
