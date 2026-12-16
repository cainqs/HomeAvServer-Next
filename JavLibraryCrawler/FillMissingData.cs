using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using Npgsql;

class Program
{
    static async Task Main(string[] args)
    {
        var jsonFilePath = args.Length > 0 ? args[0] : Environment.GetEnvironmentVariable("EXPORT_JSON") ?? "";
        var batchSize = args.Length > 1 ? int.Parse(args[1]) : 1000;

        if (string.IsNullOrEmpty(jsonFilePath))
        {
            Console.WriteLine("用法: FillMissingData <json文件> [batchSize]  或设置 EXPORT_JSON 环境变量");
            return;
        }

        Console.WriteLine($"Loading JSON file: {jsonFilePath}");
        var jsonData = await LoadJsonFile(jsonFilePath);
        Console.WriteLine($"Loaded {jsonData.Count} records from JSON");

        var connectionString = Environment.GetEnvironmentVariable("PG_CONNECTION_STRING") ?? "";
        if (string.IsNullOrEmpty(connectionString))
        {
            Console.WriteLine("请设置 PG_CONNECTION_STRING 环境变量（例如 Host=...;Port=...;Username=...;Password=...;Database=...）");
            return;
        }

        int updatedDirector = 0;
        int updatedActors = 0;
        int matchedCount = 0;

        using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();

        // Build JSON lookup dictionary
        var jsonByCode = new Dictionary<string, JsonRecord>();
        foreach (var item in jsonData)
        {
            var code = item.AvId?.ToUpper();
            if (!string.IsNullOrEmpty(code))
            {
                jsonByCode[code] = item;
            }
        }
        Console.WriteLine($"Unique codes in JSON: {jsonByCode.Count}");

        // Get all codes from PostgreSQL
        var pgCodes = new HashSet<string>();
        using (var cmd = new NpgsqlCommand("SELECT code FROM videos WHERE code IS NOT NULL AND code != ''", conn))
        using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                var code = reader.GetString(0).ToUpper();
                pgCodes.Add(code);
            }
        }
        Console.WriteLine($"Unique codes in PostgreSQL: {pgCodes.Count}");

        // Find matching codes
        var matchingCodes = new List<string>();
        foreach (var code in pgCodes)
        {
            if (jsonByCode.ContainsKey(code))
            {
                matchingCodes.Add(code);
            }
        }
        Console.WriteLine($"Matching codes: {matchingCodes.Count}");

        // Process in batches
        var totalBatches = (matchingCodes.Count + batchSize - 1) / batchSize;
        Console.WriteLine($"Processing {totalBatches} batches...");

        for (int batch = 0; batch < totalBatches; batch++)
        {
            var start = batch * batchSize;
            var end = Math.Min(start + batchSize, matchingCodes.Count);
            var batchCodes = matchingCodes.GetRange(start, end - start);

            foreach (var code in batchCodes)
            {
                var jsonRecord = jsonByCode[code];

                // Get current PG record
                using var selectCmd = new NpgsqlCommand(
                    "SELECT id, director, actors FROM videos WHERE UPPER(code) = @code", conn);
                selectCmd.Parameters.AddWithValue("code", code);

                int? videoId = null;
                string? currentDirector = null;
                string? currentActors = null;

                using (var reader = await selectCmd.ExecuteReaderAsync())
                {
                    if (await reader.ReadAsync())
                    {
                        videoId = reader.GetInt32(0);
                        currentDirector = reader.IsDBNull(1) ? null : reader.GetString(1);
                        currentActors = reader.IsDBNull(2) ? null : reader.GetString(2);
                    }
                }

                if (videoId == null) continue;

                matchedCount++;
                bool needUpdateDirector = ShouldUpdateDirector(currentDirector, jsonRecord);
                bool needUpdateActors = ShouldUpdateActors(currentActors, jsonRecord);

                if (needUpdateDirector || needUpdateActors)
                {
                    var updateSql = new List<string>();
                    var parameters = new List<NpgsqlParameter>();

                    if (needUpdateDirector)
                    {
                        updateSql.Add("director = @director");
                        parameters.Add(new NpgsqlParameter("director", jsonRecord.FirstMaker ?? (object)DBNull.Value));
                        updatedDirector++;
                    }

                    if (needUpdateActors)
                    {
                        updateSql.Add("actors = @actors::jsonb");
                        parameters.Add(new NpgsqlParameter("actors", JsonSerializer.Serialize(jsonRecord.Actors)));
                        updatedActors++;
                    }

                    updateSql.Add("updated_at = CURRENT_TIMESTAMP");

                    var sql = $"UPDATE videos SET {string.Join(", ", updateSql)} WHERE id = @id";
                    using var updateCmd = new NpgsqlCommand(sql, conn);
                    updateCmd.Parameters.AddWithValue("id", videoId);
                    foreach (var p in parameters)
                    {
                        updateCmd.Parameters.Add(p);
                    }
                    await updateCmd.ExecuteNonQueryAsync();
                }
            }

            if ((batch + 1) % 10 == 0 || batch == totalBatches - 1)
            {
                Console.WriteLine($"Progress: {end}/{matchingCodes.Count} ({end * 100.0 / matchingCodes.Count:F1}%) - Updated director: {updatedDirector}, Updated actors: {updatedActors}");
            }
        }

        Console.WriteLine($"\n=== Completed ===");
        Console.WriteLine($"Matched records: {matchedCount}");
        Console.WriteLine($"Updated director: {updatedDirector}");
        Console.WriteLine($"Updated actors: {updatedActors}");
    }

    static bool ShouldUpdateDirector(string? current, JsonRecord json)
    {
        if (string.IsNullOrEmpty(current) || current == "null" || current == "[]") return false;
        if (string.IsNullOrEmpty(json.FirstMaker)) return false;
        return true;
    }

    static bool ShouldUpdateActors(string? current, JsonRecord json)
    {
        if (string.IsNullOrEmpty(current) || current == "null" || current == "[]" || current == "[\"\"]") return false;
        if (json.Actors == null || json.Actors.Count == 0) return false;
        return true;
    }

    static async Task<List<JsonRecord>> LoadJsonFile(string path)
    {
        var records = new List<JsonRecord>();
        var json = await File.ReadAllTextAsync(path);
        using var doc = JsonDocument.Parse(json);
        foreach (var element in doc.RootElement.EnumerateArray())
        {
            var record = new JsonRecord();
            record.AvId = element.TryGetProperty("av_id", out var avId) ? avId.GetString() : null;
            record.Name = element.TryGetProperty("name", out var name) ? name.GetString() : null;
            record.Actors = new List<string>();
            record.Makers = new List<string>();
            record.Genres = new List<string>();

            if (element.TryGetProperty("infos", out var infos))
            {
                try
                {
                    using var infosDoc = JsonDocument.Parse(infos.GetString() ?? "[]");
                    foreach (var info in infosDoc.RootElement.EnumerateArray())
                    {
                        if (!info.TryGetProperty("Type", out var typeElement)) continue;
                        var type = typeElement.GetInt32();
                        var nameValue = info.TryGetProperty("Name", out var nameProp) ? nameProp.GetString() : null;

                        if (string.IsNullOrEmpty(nameValue)) continue;

                        if (type == 2) // Actor
                        {
                            record.Actors.Add(nameValue);
                        }
                        else if (type == 5) // Maker
                        {
                            record.Makers.Add(nameValue);
                            if (record.FirstMaker == null) record.FirstMaker = nameValue;
                        }
                        else if (type == 1) // Genre
                        {
                            record.Genres.Add(nameValue);
                        }
                    }
                }
                catch { }
            }

            records.Add(record);
        }
        return records;
    }

    class JsonRecord
    {
        public string? AvId { get; set; }
        public string? Name { get; set; }
        public List<string> Actors { get; set; } = new();
        public List<string> Makers { get; set; } = new();
        public List<string> Genres { get; set; } = new();
        public string? FirstMaker { get; set; }
    }
}
