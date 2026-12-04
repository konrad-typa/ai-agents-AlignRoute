using CallApp.Models;

namespace CallApp.Services;

public sealed class TranscriptChunker(int maxTurnsPerChunk = 3, int overlapTurns = 1, int maxChunkChars = 450)
{
    public IReadOnlyList<TranscriptChunk> Chunk(CallRecord call)
    {
        var lines = call.FullTranscript
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (lines.Length == 0)
        {
            return [];
        }

        // Dla bardzo krótkich transkrypcji lub gdy wszystko mieści się w jednym oknie,
        // dzielimy po turach dialogu z nakładką, żeby zachować kontekst pytanie-odpowiedź
        // oraz łatwo skalować rozwiązanie na długie rozmowy.
        var chunks = new List<TranscriptChunk>();
        var start = 0;
        var chunkIndex = 0;

        while (start < lines.Length)
        {
            var end = start;
            var charCount = 0;

            while (end < lines.Length && (end - start) < maxTurnsPerChunk)
            {
                var nextLen = lines[end].Length + (end > start ? 1 : 0);
                if (end > start && charCount + nextLen > maxChunkChars)
                {
                    break;
                }

                charCount += nextLen;
                end++;
            }

            if (end == start)
            {
                end = start + 1;
            }

            var content = string.Join(Environment.NewLine, lines[start..end]);
            chunks.Add(new TranscriptChunk(call.CallId, chunkIndex++, content));

            if (end >= lines.Length)
            {
                break;
            }

            var step = Math.Max(1, (end - start) - overlapTurns);
            start += step;
        }

        return chunks;
    }
}
