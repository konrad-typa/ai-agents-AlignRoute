using System.Net.Http.Headers;
using System.Text.Json;
using A2UI.HelloWorld;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

var llmBaseUrl = (Environment.GetEnvironmentVariable("LLM_BASE_URL")
    ?? "https://llm.hpc.psnc.pl/v1").TrimEnd('/') + "/";
var llmApiKey = Environment.GetEnvironmentVariable("LLM_API_KEY") ?? string.Empty;
var llmModel = Environment.GetEnvironmentVariable("LLM_CHAT_MODEL")
    ?? "gpt-oss_120b";

var http = new HttpClient
{
    BaseAddress = new Uri(llmBaseUrl),
    Timeout = TimeSpan.FromMinutes(3)
};

if (!string.IsNullOrWhiteSpace(llmApiKey))
{
    http.DefaultRequestHeaders.Authorization =
        new AuthenticationHeaderValue("Bearer", llmApiKey);
}

var examplePath = Path.Combine(app.Environment.ContentRootPath, "Surfaces", "hello.json");
var example = File.ReadAllText(examplePath);

var instructions = $$"""
    You generate A2UI 1.0 forms.
    Return only a JSON object with a "messages" array.
    Copy the message structure and catalogId from the reference.
    Use only Column, Row, Text, TextField, CheckBox, DateTimeInput and Button.
    For TextField, "variant" MUST be one of "shortText", "longText", "number", or "obscured" (never "email", "date", "time", "tel", etc.; use "shortText" for email or phone fields).
    For CheckBox use properties "label" (string) and "value": { "@path": "/..." } initialized to false in updateDataModel.
    For DateTimeInput use properties "label" (string), "value": { "@path": "/..." } initialized to "" in updateDataModel, "enableDate" (boolean) and "enableTime" (boolean). Use DateTimeInput for date and/or time fields.
    Use surfaceId "hello" and root component id "root".
    All component ids must be unique and references must exist.
    Initialize every TextField, CheckBox and DateTimeInput binding in the data model.
    Use @path for bindings. Use text values for TextField and DateTimeInput inputs and boolean values for CheckBox inputs.
    Every submit button must emit action.event.name "submitForm"
    with context containing the current input values.
    Include a Text component bound to /result and initialize /result.
    Do not generate HTML, JavaScript, URLs, functions or @call.
    Use labels in the user's language.

    Reference example:
    {{example}}
    """;

app.MapGet("/api/ui", () => Results.File(examplePath, "application/json"));

app.MapPost("/api/generate", async (
    GenerateRequest request, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(request.Prompt))
        return Results.BadRequest("Podaj polecenie.");

    if (string.IsNullOrWhiteSpace(llmApiKey))
        return Results.Problem(
            "Brak klucza API w zmiennej środowiskowej LLM_API_KEY.",
            statusCode: 500);

    try
    {
        using var response = await http.PostAsJsonAsync("chat/completions",
            new
            {
                model = llmModel,
                temperature = 0,
                response_format = new { type = "json_object" },
                messages = new[]
                {
                    new { role = "system", content = instructions },
                    new { role = "user", content = request.Prompt }
                }
            }, ct);

        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync(ct);
            return Results.Problem(
                $"Błąd API PCSS ({(int)response.StatusCode}): {errorBody}",
                statusCode: 502);
        }

        var result = await response.Content
            .ReadFromJsonAsync<JsonElement>(cancellationToken: ct);

        var content = result.GetProperty("choices")[0]
            .GetProperty("message")
            .GetProperty("content")
            .GetString();

        if (string.IsNullOrWhiteSpace(content))
            return Results.Problem("Pusta odpowiedź modelu.", statusCode: 502);

        content = StripMarkdownCodeFences(content);

        using var document = JsonDocument.Parse(content);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("messages", out var messages) ||
            messages.ValueKind != JsonValueKind.Array ||
            messages.GetArrayLength() == 0)
            return Results.Problem("Oczekiwano tablicy messages.", statusCode: 502);

        var validationErrors = A2uiValidator.Validate(messages);
        if (validationErrors.Count > 0)
        {
            return Results.Problem(
                "Wygenerowany A2UI nie przeszedł walidacji: " + string.Join("; ", validationErrors),
                statusCode: 502);
        }

        return Results.Ok(messages.Clone());
    }
    catch (JsonException)
    {
        return Results.Problem("Niepoprawny JSON modelu.", statusCode: 502);
    }
    catch (HttpRequestException ex)
    {
        return Results.Problem($"Nie można połączyć się z API PCSS: {ex.Message}", statusCode: 502);
    }
    catch (TaskCanceledException) when (!ct.IsCancellationRequested)
    {
        return Results.Problem("Przekroczono czas generowania.", statusCode: 504);
    }
});

// Jedna znana akcja demonstracyjna, bez wykonywania realnych operacji.
app.MapPost("/api/action", (JsonElement request) =>
{
    if (request.ValueKind != JsonValueKind.Object ||
        !request.TryGetProperty("action", out var action) ||
        action.ValueKind != JsonValueKind.Object ||
        !action.TryGetProperty("name", out var name) ||
        name.ValueKind != JsonValueKind.String ||
        name.GetString() != "submitForm" ||
        !action.TryGetProperty("surfaceId", out var surfaceId) ||
        surfaceId.ValueKind != JsonValueKind.String ||
        surfaceId.GetString() != "hello" ||
        !action.TryGetProperty("context", out var context) ||
        context.ValueKind != JsonValueKind.Object)
        return Results.BadRequest("Nieobsługiwana akcja.");

    // W laboratorium używamy wyłącznie fikcyjnych danych.
    Console.WriteLine("Action context: " + context.GetRawText());

    return Results.Ok(new[]
    {
        new
        {
            version = "1.0",
            updateDataModel = new
            {
                surfaceId = "hello",
                path = "/result",
                value = "Odebrano dane formularza (tryb demonstracyjny)."
            }
        }
    });
});

app.Run();

static string StripMarkdownCodeFences(string text)
{
    var trimmed = text.Trim();
    if (!trimmed.StartsWith("```", StringComparison.Ordinal))
        return trimmed;

    var firstNewline = trimmed.IndexOf('\n');
    if (firstNewline >= 0)
        trimmed = trimmed[(firstNewline + 1)..];

    if (trimmed.EndsWith("```", StringComparison.Ordinal))
        trimmed = trimmed[..^3];

    return trimmed.Trim();
}

record GenerateRequest(string Prompt);
