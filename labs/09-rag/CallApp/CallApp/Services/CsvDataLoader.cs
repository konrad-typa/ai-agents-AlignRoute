using System.Globalization;
using System.Text;
using CallApp.Models;

namespace CallApp.Services;

public sealed record LoadedDataset(
    IReadOnlyList<ClientRecord> Clients,
    IReadOnlyList<ClientPhoneRecord> ClientPhones,
    IReadOnlyList<CallRecord> Calls);

public sealed class CsvDataLoader
{
    public LoadedDataset Load(string dataDirectory)
    {
        if (!Directory.Exists(dataDirectory))
        {
            throw new DirectoryNotFoundException($"Nie znaleziono katalogu z danymi: {dataDirectory}");
        }

        var clients = LoadClients(Path.Combine(dataDirectory, "klienci.csv"));
        var phones = LoadPhones(Path.Combine(dataDirectory, "telefony.csv"));
        var calls = LoadCalls(dataDirectory, Path.Combine(dataDirectory, "rozmowy.csv"));

        return new LoadedDataset(clients, phones, calls);
    }

    private static List<ClientRecord> LoadClients(string path)
    {
        var results = new List<ClientRecord>();
        foreach (var cols in ReadCsvRows(path))
        {
            if (cols.Count < 2)
            {
                continue;
            }

            results.Add(new ClientRecord(
                ClientId: cols[0].Trim(),
                Name: cols[1].Trim()));
        }

        return results;
    }

    private static List<ClientPhoneRecord> LoadPhones(string path)
    {
        var results = new List<ClientPhoneRecord>();
        foreach (var cols in ReadCsvRows(path))
        {
            if (cols.Count < 2)
            {
                continue;
            }

            var rawPhone = cols[1].Trim();
            results.Add(new ClientPhoneRecord(
                ClientId: cols[0].Trim(),
                RawPhone: rawPhone,
                NormalizedPhone: PhoneNormalizer.Normalize(rawPhone)));
        }

        return results;
    }

    private static List<CallRecord> LoadCalls(string dataDirectory, string path)
    {
        var results = new List<CallRecord>();
        foreach (var cols in ReadCsvRows(path))
        {
            if (cols.Count < 4)
            {
                continue;
            }

            var callId = cols[0].Trim();
            var date = DateOnly.ParseExact(cols[1].Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture);
            var rawPhone = cols[2].Trim();
            var transcriptRelativePath = cols[3].Trim();
            var transcriptFullPath = Path.Combine(dataDirectory, transcriptRelativePath);

            if (!File.Exists(transcriptFullPath))
            {
                throw new FileNotFoundException($"Brak pliku transkrypcji dla rozmowy {callId}: {transcriptFullPath}");
            }

            var transcript = File.ReadAllText(transcriptFullPath, Encoding.UTF8).Trim();

            results.Add(new CallRecord(
                CallId: callId,
                CallDate: date,
                RawPhone: rawPhone,
                NormalizedPhone: PhoneNormalizer.Normalize(rawPhone),
                TranscriptFile: transcriptRelativePath,
                FullTranscript: transcript));
        }

        return results;
    }

    private static IEnumerable<List<string>> ReadCsvRows(string path)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Brak pliku CSV: {path}");
        }

        var lines = File.ReadAllLines(path, Encoding.UTF8);
        for (var i = 1; i < lines.Length; i++) // pomijamy nagłówek
        {
            var line = lines[i].Trim();
            if (string.IsNullOrEmpty(line))
            {
                continue;
            }

            yield return ParseCsvLine(line);
        }
    }

    private static List<string> ParseCsvLine(string line)
    {
        var fields = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '"')
            {
                if (inQuotes && i + 1 < line.Length && line[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else
                {
                    inQuotes = !inQuotes;
                }
            }
            else if (c == ',' && !inQuotes)
            {
                fields.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }

        fields.Add(current.ToString());
        return fields;
    }
}
