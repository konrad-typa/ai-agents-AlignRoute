namespace CallApp.Models;

public sealed record ClientRecord(string ClientId, string Name);

public sealed record ClientPhoneRecord(string ClientId, string RawPhone, string NormalizedPhone);

public sealed record CallRecord(
    string CallId,
    DateOnly CallDate,
    string RawPhone,
    string NormalizedPhone,
    string TranscriptFile,
    string FullTranscript);

public sealed record TranscriptChunk(
    string CallId,
    int ChunkIndex,
    string Content);

public sealed record CallSummary(
    string CallId,
    DateOnly CallDate,
    string RawPhone,
    string NormalizedPhone,
    string? ClientId,
    string? ClientName)
{
    public string DisplayClient => ClientName is not null
        ? $"{ClientName} ({ClientId})"
        : "Klient nieznany";
}

public sealed record SearchResult(
    string CallId,
    DateOnly CallDate,
    string RawPhone,
    string NormalizedPhone,
    string? ClientId,
    string? ClientName,
    int ChunkIndex,
    string Fragment,
    string FullTranscript,
    double VectorSimilarity,
    double LexicalScore,
    double HybridScore)
{
    public string DisplayClient => ClientName is not null
        ? $"{ClientName} ({ClientId})"
        : "Klient nieznany";
}

public sealed record SearchFilter(
    string? ClientId = null,
    string? RawPhone = null,
    string? NormalizedPhone = null)
{
    public bool HasAny => !string.IsNullOrWhiteSpace(ClientId) || !string.IsNullOrWhiteSpace(NormalizedPhone);

    public string FormatLabel()
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(ClientId))
        {
            parts.Add($"klient={ClientId}");
        }

        if (!string.IsNullOrWhiteSpace(NormalizedPhone))
        {
            parts.Add(RawPhone is not null && RawPhone != NormalizedPhone
                ? $"telefon={RawPhone} ({NormalizedPhone})"
                : $"telefon={NormalizedPhone}");
        }

        return string.Join(", ", parts);
    }
}

public sealed record RagAnswer(
    string Question,
    string Answer,
    IReadOnlyList<SearchResult> Sources,
    bool UsedLlm);
