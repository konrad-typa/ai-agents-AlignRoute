namespace CallApp.Config;

public sealed record AppConfig(
    string ConnectionString,
    string LlmBaseUrl,
    string LlmApiKey,
    string EmbeddingModel,
    int EmbeddingDimensions,
    string ChatModel,
    string DefaultDataDirectory)
{
    public static AppConfig FromEnvironment()
    {
        var connectionString = Environment.GetEnvironmentVariable("POSTGRES_CONNECTION_STRING")
            ?? "Host=localhost;Port=5432;Database=callapp;Username=postgres;Password=postgres";

        var baseUrl = (Environment.GetEnvironmentVariable("LLM_BASE_URL")
            ?? "https://llm.hpc.psnc.pl/v1").TrimEnd('/');

        var apiKey = Environment.GetEnvironmentVariable("LLM_API_KEY") ?? string.Empty;

        var embeddingModel = Environment.GetEnvironmentVariable("EMBEDDING_MODEL")
            ?? "Qwen3-Embedding-0.6B";

        var dimensions = int.TryParse(Environment.GetEnvironmentVariable("EMBEDDING_DIMENSIONS"), out var parsedDim)
            ? parsedDim
            : 1024;

        var chatModel = Environment.GetEnvironmentVariable("LLM_CHAT_MODEL")
            ?? "DeepSeek-V4-Flash";

        var dataDir = Environment.GetEnvironmentVariable("CALLAPP_DATA_DIR")
            ?? ResolveDefaultDataDirectory();

        return new AppConfig(
            ConnectionString: connectionString,
            LlmBaseUrl: baseUrl,
            LlmApiKey: apiKey,
            EmbeddingModel: embeddingModel,
            EmbeddingDimensions: dimensions,
            ChatModel: chatModel,
            DefaultDataDirectory: dataDir);
    }

    private static string ResolveDefaultDataDirectory()
    {
        var candidates = new[]
        {
            Path.Combine(Directory.GetCurrentDirectory(), "data", "przykladowe_rozmowy"),
            Path.Combine(Directory.GetCurrentDirectory(), "..", "data", "przykladowe_rozmowy"),
            Path.Combine(Directory.GetCurrentDirectory(), "..", "..", "data", "przykladowe_rozmowy"),
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "data", "przykladowe_rozmowy")
        };

        foreach (var candidate in candidates)
        {
            var fullPath = Path.GetFullPath(candidate);
            if (Directory.Exists(fullPath))
            {
                return fullPath;
            }
        }

        return Path.GetFullPath(candidates[0]);
    }
}
