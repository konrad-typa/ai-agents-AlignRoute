using System.Globalization;
using CallApp.Config;
using CallApp.Data;
using CallApp.Models;
using CallApp.Services;

var config = AppConfig.FromEnvironment();
var repository = new CallRepository(config.ConnectionString, config.EmbeddingDimensions);

if (args.Length == 0)
{
    await RunInteractiveAsync(config, repository);
    return 0;
}

var command = args[0].ToLowerInvariant();
switch (command)
{
    case "ingest":
    {
        var dataDir = args.Length > 1 ? args[1] : config.DefaultDataDirectory;
        await RunIngestAsync(config, repository, dataDir);
        return 0;
    }

    case "calls":
    {
        var parsed = ParseSearchArgs(args[1..]);
        await repository.InitializeSchemaAsync();
        await PrintCallsAsync(repository, parsed.Filter);
        return 0;
    }

    case "search":
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine(
                "Użycie: dotnet run -- search [\"<zapytanie>\"] [--client K001] [--phone \"+48 000 000 102\"] [--top N] [--min-sim 0.58]");
            return 1;
        }

        var parsed = ParseSearchArgs(args[1..]);
        await RunSearchAsync(config, repository, parsed);
        return 0;
    }

    case "ask":
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine(
                "Użycie: dotnet run -- ask \"<pytanie>\" [--client K001] [--phone \"+48 000 000 102\"] [--top N] [--min-sim 0.58]");
            return 1;
        }

        var parsed = ParseSearchArgs(args[1..]);
        await RunAskAsync(config, repository, parsed);
        return 0;
    }

    case "help":
    case "--help":
    case "-h":
    {
        PrintHelp();
        return 0;
    }

    default:
    {
        var parsed = ParseSearchArgs(args);
        await RunAskAsync(config, repository, parsed);
        return 0;
    }
}

static async Task EnsureIndexedAsync(AppConfig config, CallRepository repository)
{
    await repository.InitializeSchemaAsync();
    var indexedCount = await repository.GetIndexedChunkCountAsync();
    if (indexedCount == 0)
    {
        Console.WriteLine("Baza jest pusta — uruchamiam automatyczne indeksowanie danych przykładowych...\n");
        await RunIngestAsync(config, repository, config.DefaultDataDirectory);
        Console.WriteLine();
    }
}

static async Task RunIngestAsync(AppConfig config, CallRepository repository, string dataDir)
{
    Console.WriteLine($"Inicjalizacja schematu PostgreSQL (embedding vector({config.EmbeddingDimensions}))...");
    await repository.InitializeSchemaAsync();

    Console.WriteLine($"Wczytywanie danych z: {dataDir}");
    var loader = new CsvDataLoader();
    var dataset = loader.Load(dataDir);

    var chunker = new TranscriptChunker();
    var allChunks = dataset.Calls
        .SelectMany(chunker.Chunk)
        .ToList();

    Console.WriteLine(
        $"Wczytano: {dataset.Clients.Count} klientów, {dataset.ClientPhones.Count} numerów, " +
        $"{dataset.Calls.Count} rozmów -> {allChunks.Count} fragmentów transkrypcji.");

    Console.WriteLine($"Generowanie embeddingów modelem {config.EmbeddingModel} ({config.LlmBaseUrl})...");
    using var embeddingClient = new EmbeddingClient(config);
    var embeddings = await embeddingClient.EmbedDocumentsAsync(
        allChunks.Select(c => c.Content).ToList());

    var paired = allChunks
        .Zip(embeddings, (chunk, emb) => (chunk, emb))
        .ToList();

    await repository.ReplaceDatasetAsync(
        dataset.Clients,
        dataset.ClientPhones,
        dataset.Calls,
        paired);

    Console.WriteLine("Indeksowanie zakończone pomyślnie.\n");
    await PrintCallsAsync(repository);
}

static async Task RunSearchAsync(
    AppConfig config,
    CallRepository repository,
    ParsedSearchArgs parsed)
{
    if (string.IsNullOrWhiteSpace(parsed.Query) && !parsed.Filter.HasAny)
    {
        Console.WriteLine("Podaj zapytanie tekstowe lub filtr (--client / --phone).");
        return;
    }

    await EnsureIndexedAsync(config, repository);

    IReadOnlyList<SearchResult> results;
    if (string.IsNullOrWhiteSpace(parsed.Query))
    {
        results = await repository.GetCallsAsSearchResultsAsync(parsed.Filter, parsed.TopK);
    }
    else
    {
        using var embeddingClient = new EmbeddingClient(config);
        var queryEmbedding = await embeddingClient.EmbedQueryAsync(parsed.Query);
        results = await repository.HybridSearchAsync(
            query: parsed.Query,
            queryEmbedding: queryEmbedding,
            topK: parsed.TopK,
            minVectorSimilarity: parsed.MinSim,
            filter: parsed.Filter);
    }

    PrintSearchResults(parsed.Query, parsed.Filter, results);
}

static async Task RunAskAsync(
    AppConfig config,
    CallRepository repository,
    ParsedSearchArgs parsed)
{
    if (string.IsNullOrWhiteSpace(parsed.Query))
    {
        Console.WriteLine("Pytanie nie może być puste.");
        return;
    }

    await EnsureIndexedAsync(config, repository);

    using var embeddingClient = new EmbeddingClient(config);
    using var ragService = new RagAnswerService(config);

    var queryEmbedding = await embeddingClient.EmbedQueryAsync(parsed.Query);
    var matches = await repository.HybridSearchAsync(
        query: parsed.Query,
        queryEmbedding: queryEmbedding,
        topK: parsed.TopK,
        minVectorSimilarity: parsed.MinSim,
        filter: parsed.Filter);

    var ragAnswer = await ragService.AnswerAsync(parsed.Query, matches);
    PrintRagAnswer(ragAnswer, parsed.Filter, config.ChatModel);
}

static async Task RunInteractiveAsync(AppConfig config, CallRepository repository)
{
    await EnsureIndexedAsync(config, repository);

    using var embeddingClient = new EmbeddingClient(config);
    using var ragService = new RagAnswerService(config);

    var activeFilter = new SearchFilter();

    Console.WriteLine("=== Wyszukiwarka rozmów z klientami (Etap 1 + Etap 2 RAG + Etap 3 Filtry) ===");
    Console.WriteLine($"Embeddingi: {config.EmbeddingModel} | LLM: {config.ChatModel}");
    Console.WriteLine("Komendy: :search <zapytanie>, :client <ID>, :phone <numer>, :clear, :calls, :reindex, :help, :exit\n");

    while (true)
    {
        var prompt = activeFilter.HasAny
            ? $"Pytanie [{activeFilter.FormatLabel()}]> "
            : "Pytanie> ";
        Console.Write(prompt);

        var input = Console.ReadLine()?.Trim();
        if (input is null || input.Equals(":exit", StringComparison.OrdinalIgnoreCase) || input.Equals("exit", StringComparison.OrdinalIgnoreCase))
        {
            break;
        }

        if (string.IsNullOrWhiteSpace(input))
        {
            continue;
        }

        if (input.Equals(":calls", StringComparison.OrdinalIgnoreCase))
        {
            await PrintCallsAsync(repository, activeFilter);
            Console.WriteLine();
            continue;
        }

        if (input.Equals(":reindex", StringComparison.OrdinalIgnoreCase))
        {
            await RunIngestAsync(config, repository, config.DefaultDataDirectory);
            Console.WriteLine();
            continue;
        }

        if (input.Equals(":clear", StringComparison.OrdinalIgnoreCase))
        {
            activeFilter = new SearchFilter();
            Console.WriteLine("Wyczyszczono aktywne filtry.\n");
            continue;
        }

        if (input.StartsWith(":client ", StringComparison.OrdinalIgnoreCase))
        {
            var clientId = input[":client ".Length..].Trim();
            activeFilter = activeFilter with { ClientId = string.IsNullOrWhiteSpace(clientId) ? null : clientId };
            Console.WriteLine($"Aktywny filtr: {(activeFilter.HasAny ? activeFilter.FormatLabel() : "brak")}\n");
            continue;
        }

        if (input.StartsWith(":phone ", StringComparison.OrdinalIgnoreCase))
        {
            var rawPhone = input[":phone ".Length..].Trim();
            var normPhone = PhoneNormalizer.Normalize(rawPhone);
            activeFilter = activeFilter with
            {
                RawPhone = string.IsNullOrWhiteSpace(rawPhone) ? null : rawPhone,
                NormalizedPhone = string.IsNullOrWhiteSpace(normPhone) ? null : normPhone
            };
            Console.WriteLine($"Aktywny filtr: {(activeFilter.HasAny ? activeFilter.FormatLabel() : "brak")}\n");
            continue;
        }

        if (input.Equals(":help", StringComparison.OrdinalIgnoreCase))
        {
            PrintHelp();
            continue;
        }

        var effectiveMinSim = activeFilter.HasAny ? 0.45 : 0.58;

        if (input.StartsWith(":search", StringComparison.OrdinalIgnoreCase))
        {
            var query = input.Length > 7 ? input[7..].Trim() : string.Empty;
            IReadOnlyList<SearchResult> results;
            if (string.IsNullOrWhiteSpace(query) && activeFilter.HasAny)
            {
                results = await repository.GetCallsAsSearchResultsAsync(activeFilter);
            }
            else
            {
                var queryEmbedding = await embeddingClient.EmbedQueryAsync(query);
                results = await repository.HybridSearchAsync(
                    query,
                    queryEmbedding,
                    minVectorSimilarity: effectiveMinSim,
                    filter: activeFilter);
            }

            PrintSearchResults(query, activeFilter, results);
            Console.WriteLine();
            continue;
        }

        var questionEmbedding = await embeddingClient.EmbedQueryAsync(input);
        var matches = await repository.HybridSearchAsync(
            input,
            questionEmbedding,
            minVectorSimilarity: effectiveMinSim,
            filter: activeFilter);
        var ragAnswer = await ragService.AnswerAsync(input, matches);
        PrintRagAnswer(ragAnswer, activeFilter, config.ChatModel);
        Console.WriteLine();
    }
}

static async Task PrintCallsAsync(CallRepository repository, SearchFilter? filter = null)
{
    var calls = await repository.GetCallsAsync(filter);
    var header = filter is { HasAny: true }
        ? $"Zaindeksowane rozmowy ({calls.Count}) [filtr: {filter.FormatLabel()}]:"
        : $"Zaindeksowane rozmowy ({calls.Count}):";
    Console.WriteLine(header);

    if (calls.Count == 0)
    {
        Console.WriteLine("  (brak rozmów spełniających kryteria)");
        return;
    }

    foreach (var call in calls)
    {
        Console.WriteLine(
            $"  {call.CallId} | {call.CallDate:yyyy-MM-dd} | {call.DisplayClient,-24} | {call.RawPhone,-18} -> {call.NormalizedPhone}");
    }
}

static void PrintSearchResults(string query, SearchFilter filter, IReadOnlyList<SearchResult> results)
{
    var queryLabel = string.IsNullOrWhiteSpace(query) ? "(wszystkie w filtrze)" : $"\"{query}\"";
    Console.WriteLine($"Zapytanie: {queryLabel}");
    if (filter.HasAny)
    {
        Console.WriteLine($"Filtr: {filter.FormatLabel()}");
    }

    Console.WriteLine(new string('-', 76));

    if (results.Count == 0)
    {
        Console.WriteLine("Brak dopasowanych rozmów w bazie (wyniki poniżej progu trafności lub poza filtrem).");
        return;
    }

    for (var i = 0; i < results.Count; i++)
    {
        var r = results[i];
        Console.WriteLine(
            $"[{i + 1}] Rozmowa: {r.CallId} | Data: {r.CallDate:yyyy-MM-dd} | Klient: {r.DisplayClient}");
        Console.WriteLine(
            $"    Telefon: {r.RawPhone} (znormalizowany: {r.NormalizedPhone}) | " +
            $"Dopasowanie: hybrid={r.HybridScore:F4}, vector={r.VectorSimilarity:F3}, lexical={r.LexicalScore:F3}");
        Console.WriteLine("    Fragment transkrypcji:");
        foreach (var line in r.Fragment.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            Console.WriteLine($"      {line}");
        }

        if (i < results.Count - 1)
        {
            Console.WriteLine();
        }
    }
}

static void PrintRagAnswer(RagAnswer rag, SearchFilter filter, string chatModel)
{
    Console.WriteLine($"Pytanie: \"{rag.Question}\"");
    if (filter.HasAny)
    {
        Console.WriteLine($"Filtr: {filter.FormatLabel()}");
    }

    Console.WriteLine(new string('=', 76));
    Console.WriteLine("Odpowiedź:");
    Console.WriteLine(rag.Answer);
    Console.WriteLine();

    if (rag.Sources.Count == 0)
    {
        Console.WriteLine("Źródła: brak dopasowanych rozmów.");
        return;
    }

    Console.WriteLine($"Źródła ({rag.Sources.Count}, model: {chatModel}):");
    foreach (var s in rag.Sources)
    {
        Console.WriteLine(
            $"  - {s.CallId} | {s.CallDate:yyyy-MM-dd} | {s.DisplayClient} | {s.RawPhone} ({s.NormalizedPhone}) " +
            $"[hybrid={s.HybridScore:F3}, vector={s.VectorSimilarity:F3}, lexical={s.LexicalScore:F3}]");
    }
}

static ParsedSearchArgs ParseSearchArgs(string[] tokens)
{
    var topK = 5;
    double? explicitMinSim = null;
    string? clientId = null;
    string? rawPhone = null;
    var queryParts = new List<string>();

    for (var i = 0; i < tokens.Length; i++)
    {
        if (tokens[i].Equals("--top", StringComparison.OrdinalIgnoreCase) && i + 1 < tokens.Length)
        {
            if (int.TryParse(tokens[++i], out var parsedTop) && parsedTop > 0)
            {
                topK = parsedTop;
            }
        }
        else if (tokens[i].Equals("--min-sim", StringComparison.OrdinalIgnoreCase) && i + 1 < tokens.Length)
        {
            if (double.TryParse(tokens[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedSim))
            {
                explicitMinSim = parsedSim;
            }
        }
        else if ((tokens[i].Equals("--client", StringComparison.OrdinalIgnoreCase) ||
                  tokens[i].Equals("-c", StringComparison.OrdinalIgnoreCase)) &&
                 i + 1 < tokens.Length)
        {
            clientId = tokens[++i].Trim();
        }
        else if ((tokens[i].Equals("--phone", StringComparison.OrdinalIgnoreCase) ||
                  tokens[i].Equals("-p", StringComparison.OrdinalIgnoreCase)) &&
                 i + 1 < tokens.Length)
        {
            rawPhone = tokens[++i].Trim();
        }
        else
        {
            queryParts.Add(tokens[i]);
        }
    }

    var normalizedPhone = string.IsNullOrWhiteSpace(rawPhone)
        ? null
        : PhoneNormalizer.Normalize(rawPhone);

    var filter = new SearchFilter(clientId, rawPhone, normalizedPhone);
    var minSim = explicitMinSim ?? (filter.HasAny ? 0.45 : 0.58);

    return new ParsedSearchArgs(
        Query: string.Join(' ', queryParts),
        TopK: topK,
        MinSim: minSim,
        Filter: filter);
}

static void PrintHelp()
{
    Console.WriteLine("""
        Użycie CallApp (Etap 1 + Etap 2 RAG + Etap 3 Filtry):
          dotnet run -- ingest [katalog_danych]                         Wczytaj CSV + transkrypcje i zapisz do PostgreSQL
          dotnet run -- search ["<zapytanie>"] [filtry] [--top N]       Etap 1: wyszukaj fragmenty rozmów (pgvector + FTS/trigram)
          dotnet run -- ask "<pytanie>" [filtry] [--top N]              Etap 2: wygeneruj odpowiedź ze źródłami (RAG)
          dotnet run -- calls [filtry]                                  Wyświetl rozmowy (wszystkie lub przefiltrowane)
          dotnet run                                                    Tryb interaktywny

        Filtry (Etap 3):
          --client, -c <ID>          Ogranicz do klienta (np. K001 — obejmuje wszystkie jego numery)
          --phone,  -p <NUMER>       Ogranicz do numeru telefonu (dowolny format, np. "+48 000 000 102" lub "000-000-102")

        Zmienne środowiskowe:
          LLM_API_KEY                  Klucz API (wymagany dla embeddingów i czatu)
          LLM_BASE_URL                 Domyślnie: https://llm.hpc.psnc.pl/v1
          EMBEDDING_MODEL              Domyślnie: Qwen3-Embedding-0.6B
          EMBEDDING_DIMENSIONS         Domyślnie: 1024
          LLM_CHAT_MODEL               Domyślnie: DeepSeek-V4-Flash (np. Bielik-11B-v3.0-Instruct)
          POSTGRES_CONNECTION_STRING   Domyślnie: Host=localhost;Port=5432;Database=callapp;Username=postgres;Password=postgres
        """);
}

internal sealed record ParsedSearchArgs(
    string Query,
    int TopK,
    double MinSim,
    SearchFilter Filter);
