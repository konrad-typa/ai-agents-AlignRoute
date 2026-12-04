using System.Globalization;
using System.Text;
using CallApp.Models;
using Npgsql;
using NpgsqlTypes;

namespace CallApp.Data;

public sealed class CallRepository(string connectionString, int embeddingDimensions)
{
    private static readonly HashSet<string> PolishStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "aby", "albo", "ale", "bo", "by", "byl", "byla", "bylo", "byly",
        "co", "czy", "dla", "do", "gdy", "go", "i", "ich", "im", "jak", "jaka",
        "jaki", "jakie", "jakiego", "jako", "je", "jego", "jej", "jest", "jeszcze",
        "juz", "kiedy", "kto", "ktora", "ktore", "ktory", "ktorych", "lub", "ma",
        "maja", "mial", "miala", "mialo", "mi", "mnie", "moze", "mu", "na", "nad",
        "nam", "nas", "nie", "nim", "o", "od", "oraz", "po", "pod", "przed", "przez",
        "przy", "sa", "sie", "ta", "tak", "te", "tego", "tej", "ten", "tez", "to",
        "tym", "u", "w", "we", "z", "za", "ze", "zeby"
    };

    public async Task InitializeSchemaAsync(CancellationToken ct = default)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);

        var ddl = $"""
            CREATE EXTENSION IF NOT EXISTS vector;
            CREATE EXTENSION IF NOT EXISTS pg_trgm;
            CREATE EXTENSION IF NOT EXISTS unaccent;

            CREATE OR REPLACE FUNCTION immutable_unaccent(text)
            RETURNS text
            LANGUAGE sql
            IMMUTABLE PARALLEL SAFE STRICT AS
            $func$
            SELECT public.unaccent('public.unaccent', $1)
            $func$;

            CREATE TABLE IF NOT EXISTS clients (
                client_id TEXT PRIMARY KEY,
                name TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS client_phones (
                normalized_phone TEXT PRIMARY KEY,
                client_id TEXT NOT NULL REFERENCES clients(client_id) ON DELETE CASCADE,
                raw_phone TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_client_phones_client_id
                ON client_phones(client_id);

            CREATE TABLE IF NOT EXISTS calls (
                call_id TEXT PRIMARY KEY,
                call_date DATE NOT NULL,
                raw_phone TEXT NOT NULL,
                normalized_phone TEXT NOT NULL,
                client_id TEXT NULL REFERENCES clients(client_id) ON DELETE SET NULL,
                transcript_file TEXT NOT NULL,
                full_transcript TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_calls_normalized_phone
                ON calls(normalized_phone);

            CREATE INDEX IF NOT EXISTS idx_calls_client_id
                ON calls(client_id);

            CREATE TABLE IF NOT EXISTS transcript_chunks (
                id BIGSERIAL PRIMARY KEY,
                call_id TEXT NOT NULL REFERENCES calls(call_id) ON DELETE CASCADE,
                chunk_index INT NOT NULL,
                content TEXT NOT NULL,
                content_normalized TEXT GENERATED ALWAYS AS (lower(immutable_unaccent(content))) STORED,
                search_vector tsvector GENERATED ALWAYS AS (to_tsvector('simple', immutable_unaccent(content))) STORED,
                embedding vector({embeddingDimensions}) NOT NULL,
                UNIQUE (call_id, chunk_index)
            );

            CREATE INDEX IF NOT EXISTS idx_transcript_chunks_call_id
                ON transcript_chunks(call_id);

            CREATE INDEX IF NOT EXISTS idx_transcript_chunks_fts
                ON transcript_chunks USING GIN (search_vector);

            CREATE INDEX IF NOT EXISTS idx_transcript_chunks_trgm
                ON transcript_chunks USING GIN (content_normalized gin_trgm_ops);

            CREATE INDEX IF NOT EXISTS idx_transcript_chunks_embedding
                ON transcript_chunks USING hnsw (embedding vector_cosine_ops);
            """;

        await using var cmd = new NpgsqlCommand(ddl, conn);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task ReplaceDatasetAsync(
        IReadOnlyList<ClientRecord> clients,
        IReadOnlyList<ClientPhoneRecord> phones,
        IReadOnlyList<CallRecord> calls,
        IReadOnlyList<(TranscriptChunk Chunk, float[] Embedding)> chunksWithEmbeddings,
        CancellationToken ct = default)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        await using (var truncateCmd = new NpgsqlCommand(
            "TRUNCATE TABLE transcript_chunks, calls, client_phones, clients RESTART IDENTITY CASCADE;",
            conn, tx))
        {
            await truncateCmd.ExecuteNonQueryAsync(ct);
        }

        foreach (var client in clients)
        {
            await using var cmd = new NpgsqlCommand(
                "INSERT INTO clients (client_id, name) VALUES (@id, @name);",
                conn, tx);
            cmd.Parameters.AddWithValue("id", client.ClientId);
            cmd.Parameters.AddWithValue("name", client.Name);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        var phoneToClient = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var phone in phones)
        {
            phoneToClient[phone.NormalizedPhone] = phone.ClientId;

            await using var cmd = new NpgsqlCommand(
                "INSERT INTO client_phones (normalized_phone, client_id, raw_phone) VALUES (@norm, @cid, @raw);",
                conn, tx);
            cmd.Parameters.AddWithValue("norm", phone.NormalizedPhone);
            cmd.Parameters.AddWithValue("cid", phone.ClientId);
            cmd.Parameters.AddWithValue("raw", phone.RawPhone);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        foreach (var call in calls)
        {
            phoneToClient.TryGetValue(call.NormalizedPhone, out var clientId);

            await using var cmd = new NpgsqlCommand(
                """
                INSERT INTO calls (call_id, call_date, raw_phone, normalized_phone, client_id, transcript_file, full_transcript)
                VALUES (@id, @date, @rawPhone, @normPhone, @clientId, @file, @transcript);
                """,
                conn, tx);
            cmd.Parameters.AddWithValue("id", call.CallId);
            cmd.Parameters.Add(new NpgsqlParameter("date", NpgsqlDbType.Date) { Value = call.CallDate });
            cmd.Parameters.AddWithValue("rawPhone", call.RawPhone);
            cmd.Parameters.AddWithValue("normPhone", call.NormalizedPhone);
            cmd.Parameters.AddWithValue("clientId", (object?)clientId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("file", call.TranscriptFile);
            cmd.Parameters.AddWithValue("transcript", call.FullTranscript);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        foreach (var (chunk, embedding) in chunksWithEmbeddings)
        {
            await using var cmd = new NpgsqlCommand(
                """
                INSERT INTO transcript_chunks (call_id, chunk_index, content, embedding)
                VALUES (@callId, @chunkIndex, @content, @embedding::vector);
                """,
                conn, tx);
            cmd.Parameters.AddWithValue("callId", chunk.CallId);
            cmd.Parameters.AddWithValue("chunkIndex", chunk.ChunkIndex);
            cmd.Parameters.AddWithValue("content", chunk.Content);
            cmd.Parameters.AddWithValue("embedding", FormatVector(embedding));
            await cmd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
    }

    public async Task<int> GetIndexedChunkCountAsync(CancellationToken ct = default)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);

        await using var cmd = new NpgsqlCommand("SELECT COUNT(*) FROM transcript_chunks;", conn);
        var result = await cmd.ExecuteScalarAsync(ct);
        return Convert.ToInt32(result, CultureInfo.InvariantCulture);
    }

    public async Task<IReadOnlyList<CallSummary>> GetCallsAsync(
        SearchFilter? filter = null,
        CancellationToken ct = default)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);

        const string sql = """
            SELECT c.call_id, c.call_date, c.raw_phone, c.normalized_phone, c.client_id, cl.name
            FROM calls c
            LEFT JOIN clients cl ON cl.client_id = c.client_id
            WHERE (@clientId::text IS NULL OR UPPER(c.client_id) = UPPER(@clientId::text))
              AND (@normalizedPhone::text IS NULL OR c.normalized_phone = @normalizedPhone::text)
            ORDER BY c.call_date, c.call_id;
            """;

        var results = new List<CallSummary>();
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.Add(new NpgsqlParameter("clientId", NpgsqlDbType.Text)
        {
            Value = string.IsNullOrWhiteSpace(filter?.ClientId) ? DBNull.Value : filter.ClientId.Trim()
        });
        cmd.Parameters.Add(new NpgsqlParameter("normalizedPhone", NpgsqlDbType.Text)
        {
            Value = string.IsNullOrWhiteSpace(filter?.NormalizedPhone) ? DBNull.Value : filter.NormalizedPhone
        });

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            results.Add(new CallSummary(
                CallId: reader.GetString(0),
                CallDate: DateOnly.FromDateTime(reader.GetDateTime(1)),
                RawPhone: reader.GetString(2),
                NormalizedPhone: reader.GetString(3),
                ClientId: reader.IsDBNull(4) ? null : reader.GetString(4),
                ClientName: reader.IsDBNull(5) ? null : reader.GetString(5)));
        }

        return results;
    }

    public async Task<IReadOnlyList<SearchResult>> GetCallsAsSearchResultsAsync(
        SearchFilter filter,
        int topK = 20,
        CancellationToken ct = default)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);

        const string sql = """
            SELECT
                c.call_id,
                c.call_date,
                c.raw_phone,
                c.normalized_phone,
                c.client_id,
                cl.name,
                c.full_transcript
            FROM calls c
            LEFT JOIN clients cl ON cl.client_id = c.client_id
            WHERE (@clientId::text IS NULL OR UPPER(c.client_id) = UPPER(@clientId::text))
              AND (@normalizedPhone::text IS NULL OR c.normalized_phone = @normalizedPhone::text)
            ORDER BY c.call_date, c.call_id
            LIMIT @topK;
            """;

        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.Add(new NpgsqlParameter("clientId", NpgsqlDbType.Text)
        {
            Value = string.IsNullOrWhiteSpace(filter.ClientId) ? DBNull.Value : filter.ClientId.Trim()
        });
        cmd.Parameters.Add(new NpgsqlParameter("normalizedPhone", NpgsqlDbType.Text)
        {
            Value = string.IsNullOrWhiteSpace(filter.NormalizedPhone) ? DBNull.Value : filter.NormalizedPhone
        });
        cmd.Parameters.AddWithValue("topK", topK);

        var results = new List<SearchResult>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var fullTranscript = reader.GetString(6);
            results.Add(new SearchResult(
                CallId: reader.GetString(0),
                CallDate: DateOnly.FromDateTime(reader.GetDateTime(1)),
                RawPhone: reader.GetString(2),
                NormalizedPhone: reader.GetString(3),
                ClientId: reader.IsDBNull(4) ? null : reader.GetString(4),
                ClientName: reader.IsDBNull(5) ? null : reader.GetString(5),
                ChunkIndex: 0,
                Fragment: fullTranscript,
                FullTranscript: fullTranscript,
                VectorSimilarity: 1.0,
                LexicalScore: 1.0,
                HybridScore: 1.0));
        }

        return results;
    }

    public async Task<IReadOnlyList<SearchResult>> HybridSearchAsync(
        string query,
        float[] queryEmbedding,
        int topK = 5,
        double minVectorSimilarity = 0.50,
        double minLexicalScore = 0.65,
        SearchFilter? filter = null,
        CancellationToken ct = default)
    {
        var tokens = ExtractSearchTokens(query);
        var orTsQuery = tokens.Count > 0 ? string.Join(" | ", tokens) : string.Empty;

        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);

        const string sql = """
            WITH scored AS (
                SELECT
                    tc.id,
                    tc.call_id,
                    tc.chunk_index,
                    tc.content,
                    (1.0 - (tc.embedding <=> @embedding::vector))::double precision AS vector_sim,
                    CASE
                        WHEN @orTsQuery <> '' THEN ts_rank_cd(tc.search_vector, to_tsquery('simple', @orTsQuery))::double precision
                        ELSE 0.0::double precision
                    END AS fts_score,
                    COALESCE((
                        SELECT AVG(
                            CASE
                                WHEN word_similarity(t, tc.content_normalized) >= 0.45
                                THEN word_similarity(t, tc.content_normalized)::double precision
                                ELSE 0.0::double precision
                            END
                        )
                        FROM unnest(@tokens::text[]) AS t
                    ), 0.0::double precision) AS trgm_score
                FROM transcript_chunks tc
                JOIN calls c ON c.call_id = tc.call_id
                WHERE (@clientId::text IS NULL OR UPPER(c.client_id) = UPPER(@clientId::text))
                  AND (@normalizedPhone::text IS NULL OR c.normalized_phone = @normalizedPhone::text)
            ),
            combined AS (
                SELECT
                    s.*,
                    LEAST(1.0::double precision, s.trgm_score + (0.5 * s.fts_score)) AS lexical_score,
                    ROW_NUMBER() OVER (ORDER BY s.vector_sim DESC, s.id ASC) AS sem_rank,
                    CASE
                        WHEN (s.trgm_score + s.fts_score) > 0.0
                        THEN ROW_NUMBER() OVER (ORDER BY (s.trgm_score + 0.5 * s.fts_score) DESC, s.vector_sim DESC, s.id ASC)
                        ELSE NULL
                    END AS lex_rank
                FROM scored s
            ),
            fused AS (
                SELECT
                    cb.*,
                    (
                        0.65 * cb.vector_sim +
                        0.35 * cb.lexical_score +
                        (0.10 / (10.0 + cb.sem_rank)) +
                        COALESCE(0.05 / (10.0 + cb.lex_rank), 0.0)
                    )::double precision AS hybrid_score
                FROM combined cb
                WHERE cb.vector_sim >= @minVectorSim
                   OR cb.lexical_score >= 0.85
                   OR (cb.lexical_score >= @minLexicalScore AND cb.vector_sim >= 0.45)
            ),
            best_per_call AS (
                SELECT
                    f.*,
                    ROW_NUMBER() OVER (
                        PARTITION BY f.call_id
                        ORDER BY f.hybrid_score DESC, f.vector_sim DESC
                    ) AS call_rank
                FROM fused f
            )
            SELECT
                c.call_id,
                c.call_date,
                c.raw_phone,
                c.normalized_phone,
                c.client_id,
                cl.name,
                b.chunk_index,
                b.content,
                c.full_transcript,
                b.vector_sim,
                b.lexical_score,
                b.hybrid_score
            FROM best_per_call b
            JOIN calls c ON c.call_id = b.call_id
            LEFT JOIN clients cl ON cl.client_id = c.client_id
            WHERE b.call_rank = 1
            ORDER BY b.hybrid_score DESC, b.vector_sim DESC
            LIMIT @topK;
            """;

        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("embedding", FormatVector(queryEmbedding));
        cmd.Parameters.AddWithValue("orTsQuery", orTsQuery);
        cmd.Parameters.Add(new NpgsqlParameter("tokens", NpgsqlDbType.Array | NpgsqlDbType.Text)
        {
            Value = tokens.ToArray()
        });
        cmd.Parameters.Add(new NpgsqlParameter("clientId", NpgsqlDbType.Text)
        {
            Value = string.IsNullOrWhiteSpace(filter?.ClientId) ? DBNull.Value : filter.ClientId.Trim()
        });
        cmd.Parameters.Add(new NpgsqlParameter("normalizedPhone", NpgsqlDbType.Text)
        {
            Value = string.IsNullOrWhiteSpace(filter?.NormalizedPhone) ? DBNull.Value : filter.NormalizedPhone
        });
        cmd.Parameters.AddWithValue("minVectorSim", minVectorSimilarity);
        cmd.Parameters.AddWithValue("minLexicalScore", minLexicalScore);
        cmd.Parameters.AddWithValue("topK", topK);

        var results = new List<SearchResult>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            results.Add(new SearchResult(
                CallId: reader.GetString(0),
                CallDate: DateOnly.FromDateTime(reader.GetDateTime(1)),
                RawPhone: reader.GetString(2),
                NormalizedPhone: reader.GetString(3),
                ClientId: reader.IsDBNull(4) ? null : reader.GetString(4),
                ClientName: reader.IsDBNull(5) ? null : reader.GetString(5),
                ChunkIndex: reader.GetInt32(6),
                Fragment: reader.GetString(7),
                FullTranscript: reader.GetString(8),
                VectorSimilarity: reader.GetDouble(9),
                LexicalScore: reader.GetDouble(10),
                HybridScore: reader.GetDouble(11)));
        }

        return results;
    }

    private static string FormatVector(float[] vector)
    {
        var sb = new StringBuilder(vector.Length * 10);
        sb.Append('[');
        for (var i = 0; i < vector.Length; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            sb.Append(vector[i].ToString("G9", CultureInfo.InvariantCulture));
        }

        sb.Append(']');
        return sb.ToString();
    }

    private static List<string> ExtractSearchTokens(string query)
    {
        var normalized = RemoveDiacritics(query).ToLowerInvariant();
        var tokens = new List<string>();
        var current = new StringBuilder();

        foreach (var ch in normalized)
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                current.Append(ch);
            }
            else if (current.Length > 0)
            {
                AddIfRelevant(current.ToString(), tokens);
                current.Clear();
            }
        }

        if (current.Length > 0)
        {
            AddIfRelevant(current.ToString(), tokens);
        }

        return tokens.Distinct(StringComparer.Ordinal).ToList();
    }

    private static void AddIfRelevant(string token, List<string> tokens)
    {
        if (token.Length < 2)
        {
            return;
        }

        if (PolishStopWords.Contains(token))
        {
            return;
        }

        tokens.Add(token);
    }

    private static string RemoveDiacritics(string text)
    {
        // Polska litera ł/Ł nie rozkłada się przez FormD, więc mapujemy ją jawnie.
        var replaced = text
            .Replace('ł', 'l')
            .Replace('Ł', 'L')
            .Normalize(NormalizationForm.FormD);

        var sb = new StringBuilder(replaced.Length);
        foreach (var ch in replaced)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
            {
                sb.Append(ch);
            }
        }

        return sb.ToString().Normalize(NormalizationForm.FormC);
    }
}
