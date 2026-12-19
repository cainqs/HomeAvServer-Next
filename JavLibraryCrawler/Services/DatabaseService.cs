using System.Net;
using System.Net.Http;
using System.Text.Json;
using JavLibraryCrawler.Models;
using Npgsql;

namespace JavLibraryCrawler.Services;

public class DatabaseService
{
    private string _connectionString;
    private readonly ILogger<DatabaseService> _logger;
    private readonly IHttpClientFactory _httpClientFactory;

    public DatabaseService(ILogger<DatabaseService> logger, IHttpClientFactory httpClientFactory)
    {
        _logger = logger;
        _httpClientFactory = httpClientFactory;
        _connectionString = CrawlerSetting.DbConnectionString;
        InitializeDatabase();
    }

    /// <summary>配置页修改 DB 连接后热生效：重新读取 CrawlerSetting（后续查询用新连接串）。</summary>
    public void Reconfigure()
    {
        _connectionString = CrawlerSetting.DbConnectionString;
    }

    /// <summary>
    /// Download image and convert to base64 data URI
    /// </summary>
    public async Task<string?> GetImageAsBase64(string imageUrl, string? referer = null)
    {
        if (string.IsNullOrEmpty(imageUrl)) return null;

        try
        {
            var handler = new HttpClientHandler();
            var client = new HttpClient(handler);
            client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
            client.Timeout = TimeSpan.FromSeconds(10);

            if (!string.IsNullOrEmpty(referer))
            {
                client.DefaultRequestHeaders.Add("Referer", referer);
            }

            var urlToUse = imageUrl;

            var response = await client.GetAsync(urlToUse);
            if (!response.IsSuccessStatusCode)
            {
                // Try original URL as fallback
                if (urlToUse != imageUrl)
                {
                    response = await client.GetAsync(imageUrl);
                }
                if (!response.IsSuccessStatusCode)
                {
                    return imageUrl;
                }
            }

            var imageBytes = await response.Content.ReadAsByteArrayAsync();
            var contentType = response.Content.Headers.ContentType?.ToString() ?? "image/jpeg";
            return $"data:{contentType};base64,{Convert.ToBase64String(imageBytes)}";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to download image: {Url}", imageUrl);
            return imageUrl; // Return original URL on failure
        }
    }

    private void InitializeDatabase()
    {
        if (string.IsNullOrEmpty(CrawlerSetting.DbHost)) return;

        try
        {
            // First connect to default postgres database to create our database if needed
            var defaultConnectionString = $"Host={CrawlerSetting.DbHost};Port={CrawlerSetting.DbPort};Username={CrawlerSetting.DbUsername};Password={CrawlerSetting.DbPassword};Database=postgres";
            using var defaultConn = new NpgsqlConnection(defaultConnectionString);
            defaultConn.Open();

            // Check if database exists, if not create it
            var checkDbCmd = new NpgsqlCommand("SELECT 1 FROM pg_database WHERE datname = 'javlibrary'", defaultConn);
            var dbExists = checkDbCmd.ExecuteScalar();
            if (dbExists == null)
            {
                // Need to close default connection before creating database
                defaultConn.Close();
                using var createConn = new NpgsqlConnection(defaultConnectionString);
                createConn.Open();
                var createDbCmd = new NpgsqlCommand("CREATE DATABASE javlibrary", createConn);
                createDbCmd.ExecuteNonQuery();
                _logger.LogInformation("Created database 'javlibrary'");
            }
            else
            {
                defaultConn.Close();
            }

            // Now connect to our database
            using var conn = new NpgsqlConnection(_connectionString);
            conn.Open();

            // Create videos table with JSONB column
            var createTableSql = @"
                CREATE TABLE IF NOT EXISTS videos (
                    id SERIAL PRIMARY KEY,
                    url VARCHAR(500) UNIQUE NOT NULL,
                    code VARCHAR(100),
                    title TEXT,
                    actors JSONB,
                    director VARCHAR(200),
                    publisher VARCHAR(200),
                    studio VARCHAR(200),
                    series VARCHAR(200),
                    release_date DATE,
                    genres JSONB,
                    cover_image TEXT,
                    sample_images JSONB,
                    raw_data JSONB,
                    created_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP,
                    updated_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP
                );
                CREATE INDEX IF NOT EXISTS idx_videos_code ON videos(code);
                CREATE INDEX IF NOT EXISTS idx_videos_director ON videos(director);
                CREATE INDEX IF NOT EXISTS idx_videos_publisher ON videos(publisher);
                CREATE INDEX IF NOT EXISTS idx_videos_release_date ON videos(release_date);

                -- Create actors table for actor-based queries
                CREATE TABLE IF NOT EXISTS actors (
                    id SERIAL PRIMARY KEY,
                    name VARCHAR(200) UNIQUE NOT NULL,
                    video_count INT DEFAULT 0,
                    created_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP
                );
                CREATE INDEX IF NOT EXISTS idx_actors_name ON actors(name);

                -- Create video_actors junction table
                CREATE TABLE IF NOT EXISTS video_actors (
                    video_id INT REFERENCES videos(id) ON DELETE CASCADE,
                    actor_id INT REFERENCES actors(id) ON DELETE CASCADE,
                    PRIMARY KEY (video_id, actor_id)
                );

                -- Create genres table for genre-based queries
                CREATE TABLE IF NOT EXISTS genres (
                    id SERIAL PRIMARY KEY,
                    name VARCHAR(200) UNIQUE NOT NULL,
                    video_count INT DEFAULT 0,
                    created_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP
                );
                CREATE INDEX IF NOT EXISTS idx_genres_name ON genres(name);

                -- Create video_genres junction table
                CREATE TABLE IF NOT EXISTS video_genres (
                    video_id INT REFERENCES videos(id) ON DELETE CASCADE,
                    genre_id INT REFERENCES genres(id) ON DELETE CASCADE,
                    PRIMARY KEY (video_id, genre_id)
                );

                -- Create crawl_tasks table
                CREATE TABLE IF NOT EXISTS crawl_tasks (
                    id SERIAL PRIMARY KEY,
                    name VARCHAR(200) NOT NULL,
                    source VARCHAR(50) NOT NULL DEFAULT 'javlibrary',
                    started_at TIMESTAMP NOT NULL,
                    ended_at TIMESTAMP,
                    status VARCHAR(50) DEFAULT 'running',
                    created_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP
                );

                -- Create crawl_task_videos junction table
                CREATE TABLE IF NOT EXISTS crawl_task_videos (
                    task_id INT REFERENCES crawl_tasks(id) ON DELETE CASCADE,
                    video_id INT REFERENCES videos(id) ON DELETE CASCADE,
                    PRIMARY KEY (task_id, video_id)
                );

                -- Create magnets table
                CREATE TABLE IF NOT EXISTS magnets (
                    id SERIAL PRIMARY KEY,
                    task_id INT REFERENCES crawl_tasks(id) ON DELETE CASCADE,
                    video_id INT REFERENCES videos(id) ON DELETE CASCADE,
                    magnet_url TEXT NOT NULL,
                    file_size VARCHAR(100),
                    file_size_bytes BIGINT,
                    created_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP
                );
                CREATE INDEX IF NOT EXISTS idx_magnets_video_id ON magnets(video_id);
                CREATE INDEX IF NOT EXISTS idx_magnets_task_id ON magnets(task_id);

                -- Create users table
                CREATE TABLE IF NOT EXISTS users (
                    id SERIAL PRIMARY KEY,
                    username VARCHAR(100) UNIQUE NOT NULL,
                    password VARCHAR(255) NOT NULL,
                    created_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP
                );

                -- 旧本地文件索引表已废弃：Everything + 115 统一存 Redis（avfiles:*），启动时清理旧表
                DROP TABLE IF EXISTS local_videos;

                -- Create play_history table for video play tracking
                CREATE TABLE IF NOT EXISTS play_history (
                    id SERIAL PRIMARY KEY,
                    file_name VARCHAR(500) NOT NULL,
                    play_count INT NOT NULL DEFAULT 1,
                    updated_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP,
                    UNIQUE(file_name)
                );
                CREATE INDEX IF NOT EXISTS idx_play_history_filename ON play_history(file_name);

                -- Create favorite_codes table for 「喜爱」 (normalized full code, e.g. vdd-100)
                CREATE TABLE IF NOT EXISTS favorite_codes (
                    code VARCHAR(100) PRIMARY KEY,
                    created_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP
                );
            ";

            using var cmd = new NpgsqlCommand(createTableSql, conn);
            cmd.ExecuteNonQuery();

            // Add new columns if they don't exist (migration)
            try
            {
                var alterSql = @"
                    ALTER TABLE videos ADD COLUMN IF NOT EXISTS studio VARCHAR(200);
                    ALTER TABLE videos ADD COLUMN IF NOT EXISTS series VARCHAR(200);
                    ALTER TABLE crawl_tasks ADD COLUMN IF NOT EXISTS source VARCHAR(50) DEFAULT 'javlibrary';
                    ALTER TABLE magnets ADD COLUMN IF NOT EXISTS file_size_bytes BIGINT;
                    ALTER TABLE videos ADD COLUMN IF NOT EXISTS uuid VARCHAR(100);
                    ALTER TABLE videos ADD COLUMN IF NOT EXISTS infos TEXT;
                    ALTER TABLE videos ADD COLUMN IF NOT EXISTS pic_url TEXT;
                    ALTER TABLE videos ADD COLUMN IF NOT EXISTS av_length INT;
                    ALTER TABLE videos ADD COLUMN IF NOT EXISTS local_pic TEXT;
                    ALTER TABLE videos ADD COLUMN IF NOT EXISTS site INT DEFAULT 0;
                    ALTER TABLE videos ADD COLUMN IF NOT EXISTS file_name_without_extension VARCHAR(500);
                    ALTER TABLE play_history ADD COLUMN IF NOT EXISTS set_not_played INT DEFAULT 0;
                ";
                using var alterCmd = new NpgsqlCommand(alterSql, conn);
                alterCmd.ExecuteNonQuery();
            }
            catch
            {
                // Ignore if columns already exist
            }

            // 多来源：按 URL 域名把历史行迁移到正确 site（幂等，重启自愈）+ (code,site) 组合索引。
            // 必须在建 uq_videos_code_site 之前执行，保证 site 准确后再建唯一约束。
            try
            {
                var multiSourceSql = @"
                    UPDATE videos SET site = 1 WHERE url ILIKE '%javbus.com%' AND site <> 1;
                    UPDATE videos SET site = 0 WHERE url ILIKE '%javlibrary.com%' AND site <> 0;
                    CREATE INDEX IF NOT EXISTS idx_videos_code_site ON videos(code, site);
                ";
                using var msCmd = new NpgsqlCommand(multiSourceSql, conn);
                msCmd.ExecuteNonQuery();
            }
            catch { }

            // (code,site) 局部唯一索引：仅当维度无重复时才建（best-effort，绝不因已有脏数据打断启动）
            try
            {
                using var dupCmd = new NpgsqlCommand(@"
                    SELECT EXISTS (
                        SELECT 1 FROM videos
                        WHERE code IS NOT NULL AND site IS NOT NULL
                        GROUP BY code, site HAVING COUNT(*) > 1 LIMIT 1
                    )", conn);
                var hasDup = (bool?)(dupCmd.ExecuteScalar()) ?? false;
                if (!hasDup)
                {
                    using var uqCmd = new NpgsqlCommand(@"
                        CREATE UNIQUE INDEX IF NOT EXISTS uq_videos_code_site
                        ON videos(code, site) WHERE code IS NOT NULL AND site IS NOT NULL", conn);
                    uqCmd.ExecuteNonQuery();
                }
            }
            catch { }

            // Create common_models table
            try
            {
                var createCommonModelsSql = @"
                    CREATE TABLE IF NOT EXISTS common_models (
                        id SERIAL PRIMARY KEY,
                        name VARCHAR(200) NOT NULL,
                        url VARCHAR(500),
                        type INT NOT NULL,
                        site INT NOT NULL,
                        created_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP
                    );
                    CREATE INDEX IF NOT EXISTS idx_common_models_name ON common_models(name);
                ";
                using var modelCmd = new NpgsqlCommand(createCommonModelsSql, conn);
                modelCmd.ExecuteNonQuery();
            }
            catch
            {
                // Ignore if table already exists
            }

            // Create cookies table
            try
            {
                var createCookiesSql = @"
                    CREATE TABLE IF NOT EXISTS cookies (
                        id SERIAL PRIMARY KEY,
                        website VARCHAR(50) NOT NULL UNIQUE,
                        content TEXT NOT NULL,
                        updated_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP
                    );
                ";
                using var cookieCmd = new NpgsqlCommand(createCookiesSql, conn);
                cookieCmd.ExecuteNonQuery();
            }
            catch
            {
                // Ignore if table already exists
            }

            // Create default user if not exists（用户名/密码来自配置，未配置则跳过播种）
            if (!string.IsNullOrEmpty(CrawlerSetting.DbUsername) && !string.IsNullOrEmpty(CrawlerSetting.DbPassword))
            {
                try
                {
                    var createUserSql = @"
                        INSERT INTO users (username, password) VALUES (@username, @password)
                        ON CONFLICT (username) DO NOTHING";
                    using var userCmd = new NpgsqlCommand(createUserSql, conn);
                    userCmd.Parameters.AddWithValue("username", CrawlerSetting.DbUsername);
                    userCmd.Parameters.AddWithValue("password", CrawlerSetting.DbPassword);
                    userCmd.ExecuteNonQuery();
                }
                catch
                {
                    // Ignore
                }
            }

            _logger.LogInformation("Database initialized successfully");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to initialize database");
            throw;
        }
    }

    /// <summary>
    /// Check if video exists in database, using URL as primary key, then fallback to code+title match
    /// </summary>
    public async Task<int?> FindVideoId(Video video)
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        // First try to find by URL
        await using var cmd = new NpgsqlCommand("SELECT id FROM videos WHERE url = @url", conn);
        cmd.Parameters.AddWithValue("url", video.Url);
        var result = await cmd.ExecuteScalarAsync();
        if (result != null)
        {
            return Convert.ToInt32(result);
        }

        // 同番号跨来源不再合并：仅在 (code, site) 同时命中时才复用已有行。
        // 这样 javlibrary 的番号用 javbus 反查时会新建独立的 javbus 行（多源行彼此隔离）。
        if (!string.IsNullOrEmpty(video.Code) && video.Site.HasValue)
        {
            await using var cmd2 = new NpgsqlCommand("SELECT id FROM videos WHERE code = @code AND site = @site", conn);
            cmd2.Parameters.AddWithValue("code", video.Code);
            cmd2.Parameters.AddWithValue("site", video.Site.Value);
            var result2 = await cmd2.ExecuteScalarAsync();
            if (result2 != null)
            {
                return Convert.ToInt32(result2);
            }
        }

        return null;
    }

    /// <summary>
    /// Get video from database by ID
    /// </summary>
    private async Task<Video?> GetVideoById(NpgsqlConnection conn, int videoId)
    {
        await using var cmd = new NpgsqlCommand(@"
            SELECT id, url, code, title, actors, director, publisher, studio, series, release_date, genres, cover_image, sample_images,
                   uuid, infos, pic_url, av_length, local_pic, site, file_name_without_extension
            FROM videos WHERE id = @id", conn);
        cmd.Parameters.AddWithValue("id", videoId);

        await using var reader = await cmd.ExecuteReaderAsync();
        if (await reader.ReadAsync())
        {
            return ReadVideoFull(reader);
        }
        return null;
    }

    /// <summary>
    /// Read video with all columns including extended fields
    /// </summary>
    private Video ReadVideoFull(NpgsqlDataReader reader)
    {
        var video = new Video
        {
            Id = reader.GetInt32(0),
            Url = reader.IsDBNull(1) ? "" : reader.GetString(1),
            Code = reader.IsDBNull(2) ? "" : reader.GetString(2),
            Title = reader.IsDBNull(3) ? "" : reader.GetString(3),
            Actors = reader.IsDBNull(4) ? new List<string>() : JsonSerializer.Deserialize<List<string>>(reader.GetString(4)) ?? new List<string>(),
            Director = reader.IsDBNull(5) ? null : reader.GetString(5),
            Publisher = reader.IsDBNull(6) ? null : reader.GetString(6),
            Studio = reader.IsDBNull(7) ? null : reader.GetString(7),
            Series = reader.IsDBNull(8) ? null : reader.GetString(8),
            ReleaseDate = reader.IsDBNull(9) ? null : DateOnly.FromDateTime(reader.GetDateTime(9)),
            Genres = reader.IsDBNull(10) ? new List<string>() : JsonSerializer.Deserialize<List<string>>(reader.GetString(10)) ?? new List<string>(),
            CoverImage = reader.IsDBNull(11) ? null : reader.GetString(11),
            SampleImages = reader.IsDBNull(12) ? new List<string>() : JsonSerializer.Deserialize<List<string>>(reader.GetString(12)) ?? new List<string>(),
            Uuid = reader.IsDBNull(13) ? null : reader.GetString(13),
            Infos = reader.IsDBNull(14) ? null : reader.GetString(14),
            PicUrl = reader.IsDBNull(15) ? null : reader.GetString(15),
            AvLength = reader.IsDBNull(16) ? null : reader.GetInt32(16),
            LocalPic = reader.IsDBNull(17) ? null : reader.GetString(17),
            Site = reader.IsDBNull(18) ? null : reader.GetInt32(18),
            FileNameWithoutExtension = reader.IsDBNull(19) ? null : reader.GetString(19)
        };
        return video;
    }

    /// <summary>
    /// Insert or update video in database - only updates missing fields to preserve existing data
    /// </summary>
    public async Task<int> UpsertVideo(Video video)
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        var videoId = await FindVideoId(video);

        if (videoId != null)
        {
            // Get existing video from database
            var existingVideo = await GetVideoById(conn, videoId.Value);
            if (existingVideo != null)
            {
                // Merge: only update empty/missing fields with new values
                var mergedVideo = MergeVideo(existingVideo, video);

                // Update with merged data
                var updateSql = @"
                    UPDATE videos SET
                        code = @code,
                        title = @title,
                        actors = @actors::jsonb,
                        director = @director,
                        publisher = @publisher,
                        studio = @studio,
                        series = @series,
                        release_date = @release_date,
                        genres = @genres::jsonb,
                        cover_image = @cover_image,
                        sample_images = @sample_images::jsonb,
                        raw_data = @raw_data::jsonb,
                        site = @site,
                        updated_at = CURRENT_TIMESTAMP
                    WHERE id = @id";

                await using var cmd = new NpgsqlCommand(updateSql, conn);
                cmd.Parameters.AddWithValue("id", videoId.Value);
                cmd.Parameters.AddWithValue("site", mergedVideo.Site ?? (object)DBNull.Value);
                cmd.Parameters.AddWithValue("code", mergedVideo.Code ?? (object)DBNull.Value);
                cmd.Parameters.AddWithValue("title", mergedVideo.Title ?? (object)DBNull.Value);
                cmd.Parameters.AddWithValue("actors", JsonSerializer.Serialize(mergedVideo.Actors));
                cmd.Parameters.AddWithValue("director", mergedVideo.Director ?? (object)DBNull.Value);
                cmd.Parameters.AddWithValue("publisher", mergedVideo.Publisher ?? (object)DBNull.Value);
                cmd.Parameters.AddWithValue("studio", mergedVideo.Studio ?? (object)DBNull.Value);
                cmd.Parameters.AddWithValue("series", mergedVideo.Series ?? (object)DBNull.Value);
                cmd.Parameters.AddWithValue("release_date", mergedVideo.ReleaseDate?.ToDateTime(TimeOnly.MinValue) ?? (object)DBNull.Value);
                cmd.Parameters.AddWithValue("genres", JsonSerializer.Serialize(mergedVideo.Genres));
                cmd.Parameters.AddWithValue("cover_image", mergedVideo.CoverImage ?? (object)DBNull.Value);
                cmd.Parameters.AddWithValue("sample_images", JsonSerializer.Serialize(mergedVideo.SampleImages));
                cmd.Parameters.AddWithValue("raw_data", JsonSerializer.Serialize(mergedVideo));

                await cmd.ExecuteNonQueryAsync();
                _logger.LogInformation("Updated video {Code} (ID: {Id})", mergedVideo.Code, videoId);

                // Update actor and genre counts from merged actors/genres
                await UpdateActorAndGenreCounts(conn, videoId.Value, mergedVideo.Actors, mergedVideo.Genres);

                return videoId.Value;
            }
        }

        // Insert new
        var insertSql = @"
            INSERT INTO videos (url, code, title, actors, director, publisher, studio, series, release_date, genres, cover_image, sample_images, raw_data, site)
            VALUES (@url, @code, @title, @actors::jsonb, @director, @publisher, @studio, @series, @release_date, @genres::jsonb, @cover_image, @sample_images::jsonb, @raw_data::jsonb, @site)
            RETURNING id";

        await using var insertCmd = new NpgsqlCommand(insertSql, conn);
        insertCmd.Parameters.AddWithValue("url", video.Url);
        insertCmd.Parameters.AddWithValue("site", video.Site ?? (object)DBNull.Value);
        insertCmd.Parameters.AddWithValue("code", video.Code ?? (object)DBNull.Value);
        insertCmd.Parameters.AddWithValue("title", video.Title ?? (object)DBNull.Value);
        insertCmd.Parameters.AddWithValue("actors", JsonSerializer.Serialize(video.Actors));
        insertCmd.Parameters.AddWithValue("director", video.Director ?? (object)DBNull.Value);
        insertCmd.Parameters.AddWithValue("publisher", video.Publisher ?? (object)DBNull.Value);
        insertCmd.Parameters.AddWithValue("studio", video.Studio ?? (object)DBNull.Value);
        insertCmd.Parameters.AddWithValue("series", video.Series ?? (object)DBNull.Value);
        insertCmd.Parameters.AddWithValue("release_date", video.ReleaseDate?.ToDateTime(TimeOnly.MinValue) ?? (object)DBNull.Value);
        insertCmd.Parameters.AddWithValue("genres", JsonSerializer.Serialize(video.Genres));
        insertCmd.Parameters.AddWithValue("cover_image", video.CoverImage ?? (object)DBNull.Value);
        insertCmd.Parameters.AddWithValue("sample_images", JsonSerializer.Serialize(video.SampleImages));
        insertCmd.Parameters.AddWithValue("raw_data", JsonSerializer.Serialize(video));

        var newId = Convert.ToInt32(await insertCmd.ExecuteScalarAsync());
        _logger.LogInformation("Inserted video {Code} (ID: {Id})", video.Code, newId);

        // Update actor and genre counts
        await UpdateActorAndGenreCounts(conn, newId, video.Actors, video.Genres);

        return newId;
    }

    /// <summary>
    /// Merge new video data with existing - only fill in empty/missing fields
    /// </summary>
    private Video MergeVideo(Video existing, Video incoming)
    {
        var merged = new Video
        {
            Url = !string.IsNullOrEmpty(existing.Url) ? existing.Url : incoming.Url,
            Code = !string.IsNullOrEmpty(existing.Code) ? existing.Code : incoming.Code,
            Title = !string.IsNullOrEmpty(existing.Title) ? existing.Title : incoming.Title,
            Director = !string.IsNullOrEmpty(existing.Director) ? existing.Director : incoming.Director,
            Publisher = !string.IsNullOrEmpty(existing.Publisher) ? existing.Publisher : incoming.Publisher,
            Studio = !string.IsNullOrEmpty(existing.Studio) ? existing.Studio : incoming.Studio,
            Series = !string.IsNullOrEmpty(existing.Series) ? existing.Series : incoming.Series,
            ReleaseDate = existing.ReleaseDate ?? incoming.ReleaseDate,
            CoverImage = !string.IsNullOrEmpty(existing.CoverImage) ? existing.CoverImage : incoming.CoverImage,
            // For lists: merge and deduplicate
            Actors = MergeLists(existing.Actors, incoming.Actors),
            Genres = MergeLists(existing.Genres, incoming.Genres),
            SampleImages = MergeLists(existing.SampleImages, incoming.SampleImages),
            // 来源维度：已有行保留其来源，仅当 incoming 明确带来源时推进（保证 merge 不把 site 清成 null）
            Site = incoming.Site ?? existing.Site
        };
        return merged;
    }

    /// <summary>
    /// Merge two lists, keeping unique items
    /// </summary>
    private List<string> MergeLists(List<string> existing, List<string> incoming)
    {
        var merged = new HashSet<string>(existing);
        foreach (var item in incoming)
        {
            merged.Add(item);
        }
        return merged.ToList();
    }

    private async Task UpdateActorAndGenreCounts(NpgsqlConnection conn, int videoId, List<string> actors, List<string> genres)
    {
        // Update actors
        var affectedActorIds = new List<int>();
        foreach (var actor in actors)
        {
            // Insert or get actor
            await using var actorCmd = new NpgsqlCommand(@"
                INSERT INTO actors (name) VALUES (@name) ON CONFLICT (name) DO NOTHING;
                SELECT id FROM actors WHERE name = @name;", conn);
            actorCmd.Parameters.AddWithValue("name", actor);
            var actorId = await actorCmd.ExecuteScalarAsync();
            if (actorId != null)
            {
                // Insert into junction table
                await using var junctionCmd = new NpgsqlCommand(@"
                    INSERT INTO video_actors (video_id, actor_id) VALUES (@video_id, @actor_id)
                    ON CONFLICT DO NOTHING;", conn);
                junctionCmd.Parameters.AddWithValue("video_id", videoId);
                junctionCmd.Parameters.AddWithValue("actor_id", Convert.ToInt32(actorId));
                await junctionCmd.ExecuteNonQueryAsync();
                affectedActorIds.Add(Convert.ToInt32(actorId));
            }
        }

        // 只重算本次涉及的演员计数：锁定面从整表缩到受影响行，避免并发抓取（javlibrary + javbus 同时写库）在
        // 全表 UPDATE 上互相抢行锁、超时 "Timeout during reading attempt"（Npgsql 默认命令超时 30s）。
        if (affectedActorIds.Count > 0)
        {
            await using var countCmd = new NpgsqlCommand(@"
                UPDATE actors a SET video_count = (SELECT COUNT(*) FROM video_actors va WHERE va.actor_id = a.id)
                WHERE a.id = ANY(@ids);", conn);
            countCmd.Parameters.AddWithValue("ids", affectedActorIds.ToArray());
            await countCmd.ExecuteNonQueryAsync();
        }

        // Update genres
        var affectedGenreIds = new List<int>();
        foreach (var genre in genres)
        {
            await using var genreCmd = new NpgsqlCommand(@"
                INSERT INTO genres (name) VALUES (@name) ON CONFLICT (name) DO NOTHING;
                SELECT id FROM genres WHERE name = @name;", conn);
            genreCmd.Parameters.AddWithValue("name", genre);
            var genreId = await genreCmd.ExecuteScalarAsync();
            if (genreId != null)
            {
                await using var junctionCmd = new NpgsqlCommand(@"
                    INSERT INTO video_genres (video_id, genre_id) VALUES (@video_id, @genre_id)
                    ON CONFLICT DO NOTHING;", conn);
                junctionCmd.Parameters.AddWithValue("video_id", videoId);
                junctionCmd.Parameters.AddWithValue("genre_id", Convert.ToInt32(genreId));
                await junctionCmd.ExecuteNonQueryAsync();
                affectedGenreIds.Add(Convert.ToInt32(genreId));
            }
        }

        // 同上：只重算本次涉及的片型计数
        if (affectedGenreIds.Count > 0)
        {
            await using var genreCountCmd = new NpgsqlCommand(@"
                UPDATE genres g SET video_count = (SELECT COUNT(*) FROM video_genres vg WHERE vg.genre_id = g.id)
                WHERE g.id = ANY(@ids);", conn);
            genreCountCmd.Parameters.AddWithValue("ids", affectedGenreIds.ToArray());
            await genreCountCmd.ExecuteNonQueryAsync();
        }
    }

    /// <summary>
    /// 来源优先排序表达式：按配置来源顺序（SourceFetcherRegistry.SiteIdOrder，默认 javlibrary 在前）
    /// 给 site 赋位次，未在配置中的来源置后。用于查询默认「先 javlibrary 后 javbus」。
    /// </summary>
    private static string SitePref()
    {
        var order = SourceFetcherRegistry.SiteIdOrder;
        if (order == null || order.Count == 0) return "CASE ELSE 0 END";
        var whens = string.Join(" ", order.Select((id, i) => $"WHEN {id} THEN {i}"));
        return $"CASE site {whens} ELSE 99 END";
    }

    /// <summary>
    /// Get all videos
    /// </summary>
    public async Task<List<Video>> GetAllVideos(int limit = 100, int offset = 0)
    {
        var videos = new List<Video>();
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        await using var cmd = new NpgsqlCommand($@"
            SELECT url, code, title, actors, director, publisher, release_date, genres, cover_image, sample_images, raw_data, site
            FROM videos ORDER BY {SitePref()}, updated_at DESC LIMIT @limit OFFSET @offset", conn);
        cmd.Parameters.AddWithValue("limit", limit);
        cmd.Parameters.AddWithValue("offset", offset);

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            videos.Add(ReadVideo(reader));
        }

        return videos;
    }

    /// <summary>
    /// Video summary for dropdown/selection
    /// </summary>
    public class VideoSummary
    {
        public int Id { get; set; }
        public string Code { get; set; } = "";
        public string Title { get; set; } = "";
        public List<string> Actors { get; set; } = new();
        public string? Director { get; set; }
        public string? Publisher { get; set; }
        public string? Studio { get; set; }
        public DateOnly? ReleaseDate { get; set; }
        public string? CoverImage { get; set; }
    }

    /// <summary>
    /// 下拉选项用的 reference data（actors / directors / publishers）。
    /// </summary>
    public class ReferenceData
    {
        public List<string> Actors { get; set; } = new();
        public List<string> Directors { get; set; } = new();
        public List<string> Publishers { get; set; } = new();
    }

    /// <summary>
    /// 一次性拿全部 reference data（actors / directors / publishers）。
    /// 刻意用同一个连接**串行**执行 3 条查询：Npgsql 连接非线程安全，同一连接上不能并行开多个
    /// reader（原实现 3 个 Task.Run 共享一个连接，会抛 "There is already an open DataReader"）。
    /// 串行仅多毫秒级时间，仍省去 3 次独立连接的建立往返。
    /// </summary>
    public async Task<ReferenceData> GetAllReferenceData()
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        var actors = await ReadStringColumnAsync(conn, "SELECT name FROM actors ORDER BY video_count DESC");
        var directors = await ReadStringColumnAsync(conn, "SELECT DISTINCT director FROM videos WHERE director IS NOT NULL ORDER BY director");
        var publishers = await ReadStringColumnAsync(conn, "SELECT DISTINCT publisher FROM videos WHERE publisher IS NOT NULL ORDER BY publisher");

        return new ReferenceData
        {
            Actors = actors,
            Directors = directors,
            Publishers = publishers,
        };
    }

    /// <summary>在指定连接上顺序执行一条返回单列字符串的查询，整列读入列表。</summary>
    private static async Task<List<string>> ReadStringColumnAsync(NpgsqlConnection conn, string sql)
    {
        var list = new List<string>();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            if (!reader.IsDBNull(0))
            {
                list.Add(reader.GetString(0));
            }
        }
        return list;
    }

    /// <summary>
    /// Get all videos summary (code, title, actors, director, publisher)
    /// </summary>
    public async Task<List<VideoSummary>> GetAllVideosSummary()
    {
        var videos = new List<VideoSummary>();
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        await using var cmd = new NpgsqlCommand($@"
            SELECT id, code, title, actors, director, publisher, studio, release_date, cover_image
            FROM videos ORDER BY {SitePref()}, updated_at DESC", conn);

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            videos.Add(new VideoSummary
            {
                Id = reader.GetInt32(0),
                Code = reader.IsDBNull(1) ? "" : reader.GetString(1),
                Title = reader.IsDBNull(2) ? "" : reader.GetString(2),
                Actors = reader.IsDBNull(3) ? new List<string>() : JsonSerializer.Deserialize<List<string>>(reader.GetString(3)) ?? new List<string>(),
                Director = reader.IsDBNull(4) ? null : reader.GetString(4),
                Publisher = reader.IsDBNull(5) ? null : reader.GetString(5),
                Studio = reader.IsDBNull(6) ? null : reader.GetString(6),
                ReleaseDate = reader.IsDBNull(7) ? null : DateOnly.FromDateTime(reader.GetDateTime(7)),
                CoverImage = reader.IsDBNull(8) ? null : reader.GetString(8)
            });
        }

        return videos;
    }

    /// <summary>
    /// 番号 → 封面 URL 映射（「补封面」用）：cover_image 优先、pic_url 兜底；同番号取首选来源的首个非空封面。
    /// 只查两列，避免像 GetAllVideosSummary 那样反序列化 actors 等重字段。
    /// </summary>
    public async Task<Dictionary<string, string>> GetAllCodeCovers()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        await using var cmd = new NpgsqlCommand($@"
            SELECT code, cover_image, pic_url
            FROM videos
            WHERE code IS NOT NULL AND btrim(code) <> ''
            ORDER BY {SitePref()}, id", conn);

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var code = reader.IsDBNull(0) ? "" : reader.GetString(0).Trim().ToUpperInvariant();
            if (code.Length == 0 || map.ContainsKey(code)) continue; // 首选来源已有封面，保留首个非空

            var cover = !reader.IsDBNull(1) && !string.IsNullOrWhiteSpace(reader.GetString(1))
                ? reader.GetString(1).Trim()
                : (!reader.IsDBNull(2) && !string.IsNullOrWhiteSpace(reader.GetString(2))
                    ? reader.GetString(2).Trim()
                    : "");
            if (cover.Length > 0) map[code] = cover;
        }

        return map;
    }

    /// <summary>
    /// 同番号的备用封面 URL（其它来源，如 JavLibrary 抓到的 DMM 封面）。
    /// JavBus 的 /pics/cover/ 图片对新片经常 404，/api/imageproxy 取图失败时用它兜底。
    /// </summary>
    public async Task<string?> GetAlternateCoverUrlAsync(string code)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;

        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        await using var cmd = new NpgsqlCommand(@"
            SELECT cover_image, pic_url
            FROM videos
            WHERE upper(btrim(code)) = upper(btrim(@code))
            ORDER BY CASE WHEN cover_image ILIKE '%dmm.co.jp%' THEN 0 ELSE 1 END, site, id
            LIMIT 10", conn);
        cmd.Parameters.AddWithValue("code", code.Trim());

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            for (var i = 0; i < 2; i++)
            {
                if (reader.IsDBNull(i)) continue;
                var url = reader.GetString(i).Trim();
                if (url.Length == 0) continue;
                // 跳过 JavBus 自己（失效源）与相对路径
                if (url.Contains("javbus.com", StringComparison.OrdinalIgnoreCase)) continue;
                if (url.StartsWith("/pics/", StringComparison.OrdinalIgnoreCase)) continue;
                return url;
            }
        }

        return null;
    }

    /// <summary>
    /// 按番号批量取全量元数据（库报表用）：比 GetAllVideosSummary 多出 studio / release_date / genres。
    /// 只查文件上实际出现的番号，避免全表扫描。actors / genres 列在库内为 JSON 数组字符串。
    /// </summary>
    public async Task<List<Video>> GetVideosByCodes(List<string> codes)
    {
        var videos = new List<Video>();
        var uppercase = codes
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim().ToUpperInvariant())
            .Distinct()
            .ToList();
        if (uppercase.Count == 0) return videos;

        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        // 直接用 code 列等值匹配（走 idx_videos_code 索引）；同时匹配大写/小写两种写法，
        // 兼容库里历史大小写不一致的数据，避免 67 万行 videos 表全表扫描。
        var lowercase = uppercase.Select(c => c.ToLowerInvariant()).ToArray();
        await using var cmd = new NpgsqlCommand(@"
            SELECT code, actors, director, publisher, studio, release_date, genres
            FROM videos WHERE code = ANY(@codes) OR code = ANY(@lower)", conn);
        cmd.Parameters.AddWithValue("codes", uppercase.ToArray());
        cmd.Parameters.AddWithValue("lower", lowercase);

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            videos.Add(new Video
            {
                Code = reader.IsDBNull(0) ? "" : reader.GetString(0),
                Actors = reader.IsDBNull(1) ? new List<string>()
                    : JsonSerializer.Deserialize<List<string>>(reader.GetString(1)) ?? new List<string>(),
                Director = reader.IsDBNull(2) ? null : reader.GetString(2),
                Publisher = reader.IsDBNull(3) ? null : reader.GetString(3),
                Studio = reader.IsDBNull(4) ? null : reader.GetString(4),
                ReleaseDate = reader.IsDBNull(5) ? null : DateOnly.FromDateTime(reader.GetDateTime(5)),
                Genres = reader.IsDBNull(6) ? new List<string>()
                    : JsonSerializer.Deserialize<List<string>>(reader.GetString(6)) ?? new List<string>()
            });
        }

        return videos;
    }

    /// <summary>
    /// 按番号批量取客户端卡片库匹配所需字段（标题 / 演员 / 导演 / 发行商 / 封面 / 类型）。
    /// 供远程客户端本机扫描后向服务器换取元数据；按来源优先级排序，同番号取首个。
    /// </summary>
    public async Task<List<Video>> GetVideosFullByCodes(List<string> codes)
    {
        var videos = new List<Video>();
        var uppercase = codes
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim().ToUpperInvariant())
            .Distinct()
            .ToList();
        if (uppercase.Count == 0) return videos;

        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        var lowercase = uppercase.Select(c => c.ToLowerInvariant()).ToArray();
        await using var cmd = new NpgsqlCommand($@"
            SELECT code, title, actors, director, publisher, cover_image, pic_url, genres
            FROM videos WHERE code = ANY(@codes) OR code = ANY(@lower)
            ORDER BY {SitePref()}, id", conn);
        cmd.Parameters.AddWithValue("codes", uppercase.ToArray());
        cmd.Parameters.AddWithValue("lower", lowercase);

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            videos.Add(new Video
            {
                Code = reader.IsDBNull(0) ? "" : reader.GetString(0),
                Title = reader.IsDBNull(1) ? "" : reader.GetString(1),
                Actors = reader.IsDBNull(2) ? new List<string>()
                    : JsonSerializer.Deserialize<List<string>>(reader.GetString(2)) ?? new List<string>(),
                Director = reader.IsDBNull(3) ? null : reader.GetString(3),
                Publisher = reader.IsDBNull(4) ? null : reader.GetString(4),
                CoverImage = reader.IsDBNull(5) ? null : reader.GetString(5),
                PicUrl = reader.IsDBNull(6) ? null : reader.GetString(6),
                Genres = reader.IsDBNull(7) ? new List<string>()
                    : JsonSerializer.Deserialize<List<string>>(reader.GetString(7)) ?? new List<string>()
            });
        }

        return videos;
    }

    /// <summary>
    /// Search videos by code
    /// </summary>
    public async Task<List<Video>> SearchByCode(string code)
    {
        var videos = new List<Video>();
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        await using var cmd = new NpgsqlCommand($@"
            SELECT url, code, title, actors, director, publisher, release_date, genres, cover_image, sample_images, raw_data, site
            FROM videos WHERE code ILIKE @code ORDER BY {SitePref()}, updated_at DESC", conn);
        cmd.Parameters.AddWithValue("code", $"%{code}%");

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            videos.Add(ReadVideo(reader));
        }

        return videos;
    }

    /// <summary>
    /// Get videos by actor
    /// </summary>
    public async Task<List<Video>> GetVideosByActor(string actorName)
    {
        var videos = new List<Video>();
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        await using var cmd = new NpgsqlCommand($@"
            SELECT v.url, v.code, v.title, v.actors, v.director, v.publisher, v.release_date, v.genres, v.cover_image, v.sample_images, v.raw_data, v.site
            FROM videos v
            INNER JOIN video_actors va ON v.id = va.video_id
            INNER JOIN actors a ON va.actor_id = a.id
            WHERE a.name = @actorName ORDER BY {SitePref()}, v.updated_at DESC", conn);
        cmd.Parameters.AddWithValue("actorName", actorName);

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            videos.Add(ReadVideo(reader));
        }

        return videos;
    }

    /// <summary>
    /// Get all actors
    /// </summary>
    public async Task<List<string>> GetAllActors()
    {
        var actors = new List<string>();
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        await using var cmd = new NpgsqlCommand("SELECT name FROM actors ORDER BY video_count DESC", conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            actors.Add(reader.GetString(0));
        }

        return actors;
    }

    /// <summary>
    /// Get videos by director
    /// </summary>
    public async Task<List<Video>> GetVideosByDirector(string director)
    {
        var videos = new List<Video>();
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        await using var cmd = new NpgsqlCommand($@"
            SELECT url, code, title, actors, director, publisher, release_date, genres, cover_image, sample_images, raw_data, site
            FROM videos WHERE director = @director ORDER BY {SitePref()}, updated_at DESC", conn);
        cmd.Parameters.AddWithValue("director", director);

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            videos.Add(ReadVideo(reader));
        }

        return videos;
    }

    /// <summary>
    /// Get all directors
    /// </summary>
    public async Task<List<string>> GetAllDirectors()
    {
        var directors = new List<string>();
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        await using var cmd = new NpgsqlCommand("SELECT DISTINCT director FROM videos WHERE director IS NOT NULL ORDER BY director", conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            if (!reader.IsDBNull(0))
            {
                directors.Add(reader.GetString(0));
            }
        }

        return directors;
    }

    /// <summary>
    /// Get all publishers
    /// </summary>
    public async Task<List<string>> GetAllPublishers()
    {
        var publishers = new List<string>();
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        await using var cmd = new NpgsqlCommand("SELECT DISTINCT publisher FROM videos WHERE publisher IS NOT NULL ORDER BY publisher", conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            if (!reader.IsDBNull(0))
            {
                publishers.Add(reader.GetString(0));
            }
        }

        return publishers;
    }

    /// <summary>
    /// Get videos by genre
    /// </summary>
    public async Task<List<Video>> GetVideosByGenre(string genreName)
    {
        var videos = new List<Video>();
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        await using var cmd = new NpgsqlCommand($@"
            SELECT v.url, v.code, v.title, v.actors, v.director, v.publisher, v.release_date, v.genres, v.cover_image, v.sample_images, v.raw_data, v.site
            FROM videos v
            INNER JOIN video_genres vg ON v.id = vg.video_id
            INNER JOIN genres g ON vg.genre_id = g.id
            WHERE g.name = @genreName ORDER BY {SitePref()}, v.updated_at DESC", conn);
        cmd.Parameters.AddWithValue("genreName", genreName);

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            videos.Add(ReadVideo(reader));
        }

        return videos;
    }

    /// <summary>
    /// Get all genres
    /// </summary>
    public async Task<List<string>> GetAllGenres()
    {
        var genres = new List<string>();
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        await using var cmd = new NpgsqlCommand("SELECT name FROM genres ORDER BY video_count DESC", conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            genres.Add(reader.GetString(0));
        }

        return genres;
    }

    /// <summary>
    /// Get video counts
    /// </summary>
    public async Task<Dictionary<string, int>> GetStats()
    {
        var stats = new Dictionary<string, int>();
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        await using var cmd = new NpgsqlCommand(@"
            SELECT 'videos' as type, COUNT(*) as count FROM videos
            UNION ALL SELECT 'actors' as type, COUNT(*) FROM actors
            UNION ALL SELECT 'genres' as type, COUNT(*) FROM genres;", conn);

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            stats[reader.GetString(0)] = reader.GetInt32(1);
        }

        return stats;
    }

    // ===== 「喜爱」番号（favorite_codes）=====

    private static volatile bool _favoritesTableEnsured;
    private static readonly SemaphoreSlim _favoritesEnsureLock = new(1, 1);

    private async Task EnsureFavoritesTableAsync(NpgsqlConnection conn)
    {
        if (_favoritesTableEnsured) return;
        await _favoritesEnsureLock.WaitAsync();
        try
        {
            if (!_favoritesTableEnsured)
            {
                await using var cmd = new NpgsqlCommand(@"
                    CREATE TABLE IF NOT EXISTS favorite_codes (
                        code VARCHAR(100) PRIMARY KEY,
                        created_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP
                    );", conn);
                await cmd.ExecuteNonQueryAsync();
                _favoritesTableEnsured = true;
            }
        }
        finally { _favoritesEnsureLock.Release(); }
    }

    /// <summary>全部喜爱番号（规范化小写，按字母排序）。</summary>
    public async Task<List<string>> GetFavoriteCodesAsync()
    {
        var list = new List<string>();
        if (string.IsNullOrEmpty(_connectionString)) return list;
        try
        {
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync();
            await EnsureFavoritesTableAsync(conn);
            await using var cmd = new NpgsqlCommand("SELECT code FROM favorite_codes ORDER BY code", conn);
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync()) list.Add(reader.GetString(0));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "GetFavoriteCodes failed");
        }
        return list;
    }

    /// <summary>批量添加喜爱（幂等，自动规范化）；返回最新完整列表。</summary>
    public async Task<List<string>> AddFavoriteCodesAsync(IEnumerable<string> codes)
    {
        var normalized = FavoriteCode.NormalizeMany(codes);
        if (normalized.Count == 0 || string.IsNullOrEmpty(_connectionString)) return await GetFavoriteCodesAsync();
        try
        {
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync();
            await EnsureFavoritesTableAsync(conn);
            foreach (var code in normalized)
            {
                await using var cmd = new NpgsqlCommand(
                    "INSERT INTO favorite_codes (code) VALUES (@code) ON CONFLICT (code) DO NOTHING", conn);
                cmd.Parameters.AddWithValue("code", code);
                await cmd.ExecuteNonQueryAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AddFavoriteCodes failed");
        }
        return await GetFavoriteCodesAsync();
    }

    /// <summary>批量移除喜爱；返回最新完整列表。</summary>
    public async Task<List<string>> RemoveFavoriteCodesAsync(IEnumerable<string> codes)
    {
        var normalized = FavoriteCode.NormalizeMany(codes);
        if (normalized.Count == 0 || string.IsNullOrEmpty(_connectionString)) return await GetFavoriteCodesAsync();
        try
        {
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync();
            await EnsureFavoritesTableAsync(conn);
            await using var cmd = new NpgsqlCommand("DELETE FROM favorite_codes WHERE code = ANY(@codes)", conn);
            cmd.Parameters.AddWithValue("codes", normalized.ToArray());
            await cmd.ExecuteNonQueryAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "RemoveFavoriteCodes failed");
        }
        return await GetFavoriteCodesAsync();
    }

    /// <summary>切换单个番号的喜爱状态，返回切换后的状态。</summary>
    public async Task<bool> ToggleFavoriteAsync(string code)
    {
        var normalized = FavoriteCode.Normalize(code);
        if (normalized.Length == 0 || string.IsNullOrEmpty(_connectionString)) return false;
        try
        {
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync();
            await EnsureFavoritesTableAsync(conn);
            await using (var del = new NpgsqlCommand("DELETE FROM favorite_codes WHERE code = @code", conn))
            {
                del.Parameters.AddWithValue("code", normalized);
                var deleted = await del.ExecuteNonQueryAsync();
                if (deleted > 0) return false; // 原先已喜爱 → 取消
            }
            await using (var ins = new NpgsqlCommand("INSERT INTO favorite_codes (code) VALUES (@code) ON CONFLICT (code) DO NOTHING", conn))
            {
                ins.Parameters.AddWithValue("code", normalized);
                await ins.ExecuteNonQueryAsync();
            }
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ToggleFavorite failed");
            return false;
        }
    }

    /// <summary>
    /// Dashboard 健康检查：连接状态、版本、各表行数。
    /// </summary>
    public async Task<object> GetHealthAsync()
    {
        try
        {
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync();

            string version = "";
            await using (var cmd = new NpgsqlCommand("SHOW server_version", conn))
            {
                version = (await cmd.ExecuteScalarAsync())?.ToString() ?? "";
            }

            var stats = await GetStats();
            long videoCount = stats.TryGetValue("videos", out var v) ? v : 0;

            return new
            {
                connected = true,
                host = CrawlerSetting.DbHost,
                port = CrawlerSetting.DbPort,
                database = CrawlerSetting.DbDatabase,
                version,
                videoCount,
                stats
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Database health check failed");
            return new { connected = false, host = CrawlerSetting.DbHost, port = CrawlerSetting.DbPort, database = CrawlerSetting.DbDatabase, error = ex.Message };
        }
    }

    // ========== Crawl Task Methods ==========

    public class CrawlTaskInfo
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public DateTime StartedAt { get; set; }
        public DateTime? EndedAt { get; set; }
        public string Status { get; set; } = "";
    }

    public class MagnetInfo
    {
        public int Id { get; set; }
        public string MagnetUrl { get; set; } = "";
        public string? FileSize { get; set; }
        public long FileSizeBytes { get; set; }
    }

    public class TaskListItem
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public string Source { get; set; } = "javlibrary";
        public DateTime StartedAt { get; set; }
        public DateTime? EndedAt { get; set; }
        public string Status { get; set; } = "";
        public int VideoCount { get; set; }
        public int MagnetCount { get; set; }
    }

    public class VideoWithMagnets
    {
        public int VideoId { get; set; }
        public string Code { get; set; } = "";
        public string Title { get; set; } = "";
        public List<string> Actors { get; set; } = new();
        public string? CoverImage { get; set; }
        public List<MagnetInfo> Magnets { get; set; } = new();
        // 本地文件信息
        public bool HasLocalFile { get; set; }
        public long? LocalFileSize { get; set; }
        public string? LocalFilePath { get; set; }
        // 来源维度（javlibrary=0 / javbus=1），供多源分组与切源展示
        public int? Site { get; set; }
    }

    public class CrawlTaskWithMagnets
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public DateTime StartedAt { get; set; }
        public DateTime? EndedAt { get; set; }
        public string Status { get; set; } = "";
        public List<int> VideoIds { get; set; } = new();
        public List<MagnetInfo> Magnets { get; set; } = new();
    }

    public async Task<int> CreateCrawlTask(string name, string source = "javlibrary")
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        var sql = @"INSERT INTO crawl_tasks (name, source, started_at, status) VALUES (@name, @source, @started_at, 'running') RETURNING id";
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("name", name);
        cmd.Parameters.AddWithValue("source", source);
        cmd.Parameters.AddWithValue("started_at", DateTime.Now);

        var id = Convert.ToInt32(await cmd.ExecuteScalarAsync());
        _logger.LogInformation("Created crawl task: {Name} (ID: {Id})", name, id);
        return id;
    }

    public async Task EndCrawlTask(int taskId, string status = "completed")
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        var sql = "UPDATE crawl_tasks SET ended_at = @ended_at, status = @status WHERE id = @id";
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("id", taskId);
        cmd.Parameters.AddWithValue("ended_at", DateTime.Now);
        cmd.Parameters.AddWithValue("status", status);

        await cmd.ExecuteNonQueryAsync();
        _logger.LogInformation("Ended crawl task {Id} with status: {Status}", taskId, status);
    }

    /// <summary>
    /// 查询单个任务的当前状态；任务不存在时返回 null。
    /// 供 StopTask 判断「DB 标记 running 但进程内无活跃 token」的卡住任务。
    /// </summary>
    public async Task<string?> GetCrawlTaskStatus(int taskId)
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        var sql = "SELECT status FROM crawl_tasks WHERE id = @id";
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("id", taskId);

        var result = await cmd.ExecuteScalarAsync();
        return result as string;
    }

    /// <summary>
    /// 检查是否有正在运行的任务
    /// </summary>
    public async Task<bool> HasRunningTask()
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        var sql = "SELECT COUNT(*) FROM crawl_tasks WHERE status = 'running'";
        await using var cmd = new NpgsqlCommand(sql, conn);
        var count = Convert.ToInt32(await cmd.ExecuteScalarAsync());
        return count > 0;
    }

    /// <summary>
    /// 修复所有卡住的任务
    /// </summary>
    public async Task<int> FixStuckTasks()
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        // 进程重启后上一进程的爬取无法续跑：未完成的 running 任务标记为 stopped（终止），而不是 completed。
        var sql = "UPDATE crawl_tasks SET status = 'stopped', ended_at = NOW() WHERE status = 'running' AND ended_at IS NULL";
        await using var cmd = new NpgsqlCommand(sql, conn);
        return await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Get paginated task list with video and magnet counts
    /// </summary>
    public async Task<(List<TaskListItem> Tasks, int TotalCount)> GetTaskList(int page = 1, int pageSize = 20)
    {
        var tasks = new List<TaskListItem>();
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        // Get total count
        await using var countCmd = new NpgsqlCommand("SELECT COUNT(*) FROM crawl_tasks", conn);
        var totalCount = Convert.ToInt32(await countCmd.ExecuteScalarAsync());

        // Get paginated tasks with counts
        var offset = (page - 1) * pageSize;
        var sql = @"
            SELECT t.id, t.name, t.source, t.started_at, t.ended_at, t.status,
                   (SELECT COUNT(*) FROM crawl_task_videos WHERE task_id = t.id) as video_count,
                   (SELECT COUNT(*) FROM magnets WHERE task_id = t.id) as magnet_count
            FROM crawl_tasks t
            ORDER BY t.started_at DESC
            LIMIT @limit OFFSET @offset";

        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("limit", pageSize);
        cmd.Parameters.AddWithValue("offset", offset);

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            tasks.Add(new TaskListItem
            {
                Id = reader.GetInt32(0),
                Name = reader.GetString(1),
                Source = reader.GetString(2),
                StartedAt = reader.GetDateTime(3),
                EndedAt = reader.IsDBNull(4) ? null : reader.GetDateTime(4),
                Status = reader.GetString(5),
                VideoCount = reader.GetInt32(6),
                MagnetCount = reader.GetInt32(7)
            });
        }

        return (tasks, totalCount);
    }

    /// <summary>
    /// 获取任务详情（视频 + 磁力）。一个番号合并成一张卡：把该番号所有来源行的磁力收集起来，
    /// 按文件大小倒序、按 magnet_url 去重；没有任何磁力的番号直接不返回。
    /// </summary>
    public async Task<List<VideoWithMagnets>> GetTaskVideosWithMagnets(int taskId)
    {
        var result = new List<VideoWithMagnets>();
        // code -> result 下标；code 为空时按 videoId 兜底独立成卡
        var indexByCode = new Dictionary<string, int>();
        // code -> 已见过的 magnet_url（跨来源行去重）
        var seenUrlsByCode = new Dictionary<string, HashSet<string>>();

        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        // 一次查询取回任务内每个视频行 + 其磁力行；LEFT JOIN 保留无磁力行，后续按番号聚合后剔除。
        // ORDER BY v.code 让同番号连续，子序 {SitePref()} 使首选来源行排在最前（作为卡片代表）。
        var sql = $@"
            SELECT v.id, v.code, v.title, v.actors, v.cover_image, v.site,
                   m.id as magnet_id, m.magnet_url, m.file_size, m.file_size_bytes
            FROM crawl_task_videos ctv
            INNER JOIN videos v ON ctv.video_id = v.id
            LEFT JOIN magnets m ON m.video_id = v.id AND m.task_id = @task_id
            WHERE ctv.task_id = @task_id
            ORDER BY v.code,
                     -- 同番号多源行共存时，优先取「有封面或有标题」的行当卡片代表，再按来源序；
                     -- 否则 javlibrary 对没有它条目的番号会产生裸 stub（site=0 空封面），
                     -- SitePref 把 javlibrary 排最前后卡片就会取到空封面（任务详情页封面不显示）。
                     (CASE WHEN (v.cover_image IS NOT NULL AND trim(v.cover_image) <> '')
                            OR (v.title IS NOT NULL AND trim(v.title) <> '') THEN 0 ELSE 1 END),
                     {SitePref()}, v.id, m.file_size_bytes DESC NULLS LAST";

        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("task_id", taskId);

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var videoId = reader.GetInt32(0);
            var code = reader.IsDBNull(1) ? "" : reader.GetString(1);
            var key = string.IsNullOrEmpty(code) ? $"id-{videoId}" : code;

            // 新番号：以该番号首选来源行为卡片代表（metadata 用它的）
            if (!indexByCode.TryGetValue(key, out int idx))
            {
                idx = result.Count;
                indexByCode[key] = idx;
                seenUrlsByCode[key] = new HashSet<string>(StringComparer.Ordinal);
                result.Add(new VideoWithMagnets
                {
                    VideoId = videoId,
                    Code = code,
                    Title = reader.IsDBNull(2) ? "" : reader.GetString(2),
                    Actors = reader.IsDBNull(3) ? new List<string>() :
                        JsonSerializer.Deserialize<List<string>>(reader.GetString(3)) ?? new List<string>(),
                    CoverImage = reader.IsDBNull(4) ? null : reader.GetString(4),
                    Site = reader.IsDBNull(5) ? (int?)null : reader.GetInt32(5)
                });
            }

            // 磁力合并进该番号（按 magnet_url 去重）
            if (!reader.IsDBNull(6))
            {
                // 兼容历史数据：sukebei 抓取时 href 里的 HTML 实体（如 &amp;）未被反序列化
                var url = WebUtility.HtmlDecode(reader.GetString(7));
                if (seenUrlsByCode[key].Add(url))
                {
                    result[idx].Magnets.Add(new MagnetInfo
                    {
                        Id = reader.GetInt32(6),
                        MagnetUrl = url,
                        FileSize = reader.IsDBNull(8) ? null : reader.GetString(8),
                        FileSizeBytes = reader.IsDBNull(9) ? 0 : reader.GetInt64(9)
                    });
                }
            }
        }

        // 合并后仍无磁力的番号丢弃（详情页只展示有磁力的 AV）；磁力按文件大小倒序
        result.RemoveAll(v => v.Magnets.Count == 0);
        foreach (var v in result)
        {
            v.Magnets = v.Magnets.OrderByDescending(m => m.FileSizeBytes).ThenBy(m => m.Id).ToList();
        }

        // 不再同步下载/转 base64 封面：任务详情可能包含数百个视频，逐张远程抓图会把接口拖到 10 秒以上甚至超时。
        // 直接返回封面 URL，由前端通过 /api/imageproxy（javbus）或 /api/image 异步加载。
        // 本地/115 是否已有由调用方（TasksController / ManagementApi）从 Redis avfiles 索引批量填充
        return result;
    }

    /// <summary>
    /// Delete a task and all related data
    /// </summary>
    public async Task DeleteTask(int taskId)
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        // Delete in order: magnets, task_videos, then task
        var sql = @"
            DELETE FROM magnets WHERE task_id = @task_id;
            DELETE FROM crawl_task_videos WHERE task_id = @task_id;
            DELETE FROM crawl_tasks WHERE id = @task_id;";

        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("task_id", taskId);
        await cmd.ExecuteNonQueryAsync();

        _logger.LogInformation("Deleted task {Id}", taskId);
    }

    /// <summary>
    /// Batch delete tasks and all related data
    /// </summary>
    public async Task DeleteTasks(IEnumerable<int> taskIds)
    {
        var ids = taskIds.Distinct().ToArray();
        if (ids.Length == 0)
        {
            return;
        }

        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        // Delete in order: magnets, task_videos, then task
        var sql = @"
            DELETE FROM magnets WHERE task_id = ANY(@ids);
            DELETE FROM crawl_task_videos WHERE task_id = ANY(@ids);
            DELETE FROM crawl_tasks WHERE id = ANY(@ids);";

        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("ids", ids);
        await cmd.ExecuteNonQueryAsync();

        _logger.LogInformation("Deleted {Count} tasks", ids.Length);
    }

    /// <summary>
    /// Validate user login
    /// </summary>
    public async Task<(bool Success, int? UserId)> ValidateUser(string username, string password)
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        var sql = "SELECT id, password FROM users WHERE username = @username";
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("username", username);

        await using var reader = await cmd.ExecuteReaderAsync();
        if (await reader.ReadAsync())
        {
            var storedPassword = reader.GetString(1);
            if (storedPassword == password)
            {
                return (true, reader.GetInt32(0));
            }
        }

        return (false, null);
    }

    public async Task AddVideoToTask(int taskId, int videoId)
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        var sql = "INSERT INTO crawl_task_videos (task_id, video_id) VALUES (@task_id, @video_id) ON CONFLICT DO NOTHING";
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("task_id", taskId);
        cmd.Parameters.AddWithValue("video_id", videoId);
        await cmd.ExecuteNonQueryAsync();
    }

    // 统一走 FileSizeParser（§2.3，行为由 FileSizeParserTests 锁定）
    private long ParseFileSizeToBytes(string? fileSize) => FileSizeParser.ParseToBytes(fileSize);

    public async Task AddMagnet(int taskId, int videoId, string magnetUrl, string? fileSize)
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        var fileSizeBytes = ParseFileSizeToBytes(fileSize);

        var sql = "INSERT INTO magnets (task_id, video_id, magnet_url, file_size, file_size_bytes) VALUES (@task_id, @video_id, @magnet_url, @file_size, @file_size_bytes)";
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("task_id", taskId);
        cmd.Parameters.AddWithValue("video_id", videoId);
        cmd.Parameters.AddWithValue("magnet_url", magnetUrl);
        cmd.Parameters.AddWithValue("file_size", fileSize ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("file_size_bytes", fileSizeBytes);

        await cmd.ExecuteNonQueryAsync();
        _logger.LogInformation("Added magnet for video {VideoId}: {Url}", videoId, magnetUrl);
    }

    public async Task<List<CrawlTaskWithMagnets>> GetCrawlTasks(int limit = 20)
    {
        var tasks = new List<CrawlTaskWithMagnets>();
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        var sql = @"SELECT id, name, started_at, ended_at, status FROM crawl_tasks ORDER BY started_at DESC LIMIT @limit";
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("limit", limit);

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var task = new CrawlTaskWithMagnets
            {
                Id = reader.GetInt32(0),
                Name = reader.GetString(1),
                StartedAt = reader.GetDateTime(2),
                EndedAt = reader.IsDBNull(3) ? null : reader.GetDateTime(3),
                Status = reader.GetString(4)
            };
            tasks.Add(task);
        }

        // Load video IDs and magnets for each task
        foreach (var task in tasks)
        {
            task.VideoIds = await GetTaskVideoIds(task.Id);
            task.Magnets = await GetTaskMagnets(task.Id);
        }

        return tasks;
    }

    private async Task<List<int>> GetTaskVideoIds(int taskId)
    {
        var ids = new List<int>();
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        var sql = "SELECT video_id FROM crawl_task_videos WHERE task_id = @task_id";
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("task_id", taskId);

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetInt32(0));
        }

        return ids;
    }

    private async Task<List<MagnetInfo>> GetTaskMagnets(int taskId)
    {
        var magnets = new List<MagnetInfo>();
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        var sql = "SELECT id, magnet_url, file_size, file_size_bytes FROM magnets WHERE task_id = @task_id ORDER BY file_size_bytes DESC NULLS LAST";
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("task_id", taskId);

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            magnets.Add(new MagnetInfo
            {
                Id = reader.GetInt32(0),
                MagnetUrl = WebUtility.HtmlDecode(reader.GetString(1)),
                FileSize = reader.IsDBNull(2) ? null : reader.GetString(2),
                FileSizeBytes = reader.IsDBNull(3) ? 0 : reader.GetInt64(3)
            });
        }

        return magnets;
    }

    private Video ReadVideo(NpgsqlDataReader reader)
    {
        var video = new Video
        {
            Url = reader.GetString(0),
            Code = reader.IsDBNull(1) ? "" : reader.GetString(1),
            Title = reader.IsDBNull(2) ? "" : reader.GetString(2),
            Director = reader.IsDBNull(4) ? null : reader.GetString(4),
            Publisher = reader.IsDBNull(5) ? null : reader.GetString(5),
            CoverImage = reader.IsDBNull(8) ? null : reader.GetString(8)
        };

        if (!reader.IsDBNull(3))
        {
            video.Actors = JsonSerializer.Deserialize<List<string>>(reader.GetString(3)) ?? new List<string>();
        }

        if (!reader.IsDBNull(6))
        {
            video.ReleaseDate = DateOnly.FromDateTime(reader.GetDateTime(6));
        }

        if (!reader.IsDBNull(7))
        {
            video.Genres = JsonSerializer.Deserialize<List<string>>(reader.GetString(7)) ?? new List<string>();
        }

        if (!reader.IsDBNull(9))
        {
            video.SampleImages = JsonSerializer.Deserialize<List<string>>(reader.GetString(9)) ?? new List<string>();
        }

        // site = 来源维度，位于 SELECT 末尾（url..sample_images, raw_data, site 共 12 列时在 11；
        // ReadVideoFull 等其它列序由 ReadVideoFull 单独映射）。用列名定位，避免硬编码下标错位。
        int siteIdx = -1;
        try { siteIdx = reader.GetOrdinal("site"); }
        catch (IndexOutOfRangeException) { /* 调用方未 SELECT site */ }
        video.Site = siteIdx >= 0 && !reader.IsDBNull(siteIdx) ? reader.GetInt32(siteIdx) : (int?)null;

        return video;
    }

    // ========== Play History Methods ==========

    /// <summary>
    /// Increment play count for a file, returns new count
    /// </summary>
    public async Task<int> IncrementPlayCount(string fileName)
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        var sql = @"
            INSERT INTO play_history (file_name, play_count, updated_at)
            VALUES (@file_name, 1, CURRENT_TIMESTAMP)
            ON CONFLICT (file_name) DO UPDATE SET
                play_count = play_history.play_count + 1,
                updated_at = CURRENT_TIMESTAMP
            RETURNING play_count";

        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("file_name", fileName);

        var result = await cmd.ExecuteScalarAsync();
        var count = Convert.ToInt32(result);
        _logger.LogDebug("Incremented play count for {FileName}: {Count}", fileName, count);
        return count;
    }

    /// <summary>
    /// Get play count for a file, returns 0 if not found
    /// </summary>
    public async Task<int> GetPlayCount(string fileName)
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        var sql = "SELECT play_count FROM play_history WHERE file_name = @file_name";

        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("file_name", fileName);

        var result = await cmd.ExecuteScalarAsync();
        return result != null ? Convert.ToInt32(result) : 0;
    }

    /// <summary>
    /// Reset play count for a file to 0 and set set_not_played = 1
    /// </summary>
    public async Task<bool> ResetPlayCount(string fileName)
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        var sql = @"
            UPDATE play_history
            SET play_count = 0, set_not_played = 1, updated_at = CURRENT_TIMESTAMP
            WHERE file_name = @file_name";

        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("file_name", fileName);

        var affected = await cmd.ExecuteNonQueryAsync();
        _logger.LogDebug("Reset play count for {FileName}, affected: {Affected}", fileName, affected);
        return affected > 0;
    }

    /// <summary>
    /// Batch reset play count for multiple files
    /// </summary>
    public async Task<bool> ResetPlayCountBatch(List<string> fileNames)
    {
        if (fileNames == null || fileNames.Count == 0)
            return true;

        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        var sql = @"
            UPDATE play_history
            SET play_count = 0, set_not_played = 1, updated_at = CURRENT_TIMESTAMP
            WHERE file_name = ANY(@file_names)";

        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("file_names", fileNames.ToArray());

        await cmd.ExecuteNonQueryAsync();
        _logger.LogDebug("Batch reset play count for {Count} files", fileNames.Count);
        return true;
    }

    // ========== New API Methods ==========

    /// <summary>
    /// Query videos by optional conditions (uuid, avId/ code, url, name/ title)
    /// </summary>
    public async Task<List<Video>> QueryVideos(string? uuid, string? avId, string? url, string? name)
    {
        var videos = new List<Video>();
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        var conditions = new List<string>();
        if (!string.IsNullOrEmpty(uuid))
            conditions.Add("uuid = @uuid");
        if (!string.IsNullOrEmpty(avId))
            conditions.Add("code = @avId");
        if (!string.IsNullOrEmpty(url))
            conditions.Add("url = @url");
        if (!string.IsNullOrEmpty(name))
            conditions.Add("title ILIKE @name");

        if (conditions.Count == 0)
            return videos;

        var sql = $@"
            SELECT id, url, code, title, actors, director, publisher, studio, series, release_date, genres, cover_image, sample_images,
                   uuid, infos, pic_url, av_length, local_pic, site, file_name_without_extension
            FROM videos
            WHERE {string.Join(" AND ", conditions)}
            ORDER BY {SitePref()}, id
            LIMIT 100";

        await using var cmd = new NpgsqlCommand(sql, conn);
        if (!string.IsNullOrEmpty(uuid))
            cmd.Parameters.AddWithValue("uuid", uuid);
        if (!string.IsNullOrEmpty(avId))
            cmd.Parameters.AddWithValue("avId", avId);
        if (!string.IsNullOrEmpty(url))
            cmd.Parameters.AddWithValue("url", url);
        if (!string.IsNullOrEmpty(name))
            cmd.Parameters.AddWithValue("name", $"%{name}%");

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            videos.Add(ReadVideoFull(reader));
        }

        return videos;
    }

    /// <summary>
    /// Save video and return with database ID
    /// </summary>
    public async Task<Video> SaveVideo(VideoSaveRequest request)
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        // Check if exists by URL
        await using var checkCmd = new NpgsqlCommand("SELECT id FROM videos WHERE url = @url", conn);
        checkCmd.Parameters.AddWithValue("url", request.Url);
        var existingId = await checkCmd.ExecuteScalarAsync();

        if (existingId != null)
        {
            // Update existing
            var updateSql = @"
                UPDATE videos SET
                    code = @code,
                    title = @title,
                    cover_image = @cover_image,
                    uuid = @uuid,
                    infos = @infos,
                    pic_url = @pic_url,
                    site = @site,
                    release_date = @release_date,
                    file_name_without_extension = @file_name_without_extension,
                    updated_at = CURRENT_TIMESTAMP
                WHERE id = @id";

            await using var cmd = new NpgsqlCommand(updateSql, conn);
            cmd.Parameters.AddWithValue("id", Convert.ToInt32(existingId));
            cmd.Parameters.AddWithValue("code", request.Code ?? (object)DBNull.Value);
            cmd.Parameters.AddWithValue("title", request.Title ?? (object)DBNull.Value);
            cmd.Parameters.AddWithValue("cover_image", request.CoverImage ?? (object)DBNull.Value);
            cmd.Parameters.AddWithValue("uuid", request.Uuid ?? (object)DBNull.Value);
            cmd.Parameters.AddWithValue("infos", request.Infos ?? (object)DBNull.Value);
            cmd.Parameters.AddWithValue("pic_url", request.CoverImage ?? (object)DBNull.Value); // Use CoverImage as PicUrl
            cmd.Parameters.AddWithValue("site", request.Site);
            cmd.Parameters.AddWithValue("release_date", request.ReleaseDate ?? (object)DBNull.Value);
            cmd.Parameters.AddWithValue("file_name_without_extension", request.FileNameWithoutExtension ?? (object)DBNull.Value);

            await cmd.ExecuteNonQueryAsync();

            // Return the updated video
            var video = await GetVideoById(conn, Convert.ToInt32(existingId));
            return video ?? throw new Exception("Failed to retrieve updated video");
        }
        else
        {
            // Insert new
            var insertSql = @"
                INSERT INTO videos (url, code, title, cover_image, uuid, infos, pic_url, site, release_date, file_name_without_extension, created_at, updated_at)
                VALUES (@url, @code, @title, @cover_image, @uuid, @infos, @pic_url, @site, @release_date, @file_name_without_extension, CURRENT_TIMESTAMP, CURRENT_TIMESTAMP)
                RETURNING id";

            await using var cmd = new NpgsqlCommand(insertSql, conn);
            cmd.Parameters.AddWithValue("url", request.Url);
            cmd.Parameters.AddWithValue("code", request.Code ?? (object)DBNull.Value);
            cmd.Parameters.AddWithValue("title", request.Title ?? (object)DBNull.Value);
            cmd.Parameters.AddWithValue("cover_image", request.CoverImage ?? (object)DBNull.Value);
            cmd.Parameters.AddWithValue("uuid", request.Uuid ?? (object)DBNull.Value);
            cmd.Parameters.AddWithValue("infos", request.Infos ?? (object)DBNull.Value);
            cmd.Parameters.AddWithValue("pic_url", request.CoverImage ?? (object)DBNull.Value); // Use CoverImage as PicUrl
            cmd.Parameters.AddWithValue("site", request.Site);
            cmd.Parameters.AddWithValue("release_date", request.ReleaseDate ?? (object)DBNull.Value);
            cmd.Parameters.AddWithValue("file_name_without_extension", request.FileNameWithoutExtension ?? (object)DBNull.Value);

            var newId = Convert.ToInt32(await cmd.ExecuteScalarAsync());

            // Return the new video
            var video = await GetVideoById(conn, newId);
            return video ?? throw new Exception("Failed to retrieve new video");
        }
    }

    /// <summary>
    /// Save common models (actresses, categories, directors, etc.)
    /// </summary>
    public async Task<bool> SaveCommonModels(List<CommonModelRequest> models)
    {
        if (models == null || models.Count == 0)
            return true;

        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        foreach (var model in models)
        {
            var sql = @"
                INSERT INTO common_models (name, url, type, site)
                VALUES (@name, @url, @type, @site)
                ON CONFLICT DO NOTHING";

            await using var cmd = new NpgsqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("name", model.Name);
            cmd.Parameters.AddWithValue("url", model.Url ?? (object)DBNull.Value);
            cmd.Parameters.AddWithValue("type", model.Type);
            cmd.Parameters.AddWithValue("site", model.Site);

            await cmd.ExecuteNonQueryAsync();
        }

        return true;
    }

    /// <summary>
    /// Save cookie for a website
    /// </summary>
    public async Task<bool> SaveCookie(string website, string content)
    {
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();

        var sql = @"
            INSERT INTO cookies (website, content, updated_at)
            VALUES (@website, @content, CURRENT_TIMESTAMP)
            ON CONFLICT (website) DO UPDATE SET
                content = EXCLUDED.content,
                updated_at = CURRENT_TIMESTAMP";

        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("website", website);
        cmd.Parameters.AddWithValue("content", content);

        await cmd.ExecuteNonQueryAsync();
        _logger.LogInformation("Saved cookie for {Website}", website);
        return true;
    }
}