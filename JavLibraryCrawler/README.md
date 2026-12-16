# AiAv - JavLibrary & JavBus Crawler

A self-hosted web application for crawling, managing, and searching JavLibrary/JavBus video metadata.

## Features

- **Video Metadata Crawling** - Scrape video information from JavLibrary and JavBus
- **File Rename Tool** - Rename video files based on crawled metadata
- **Local File Search** - Sync with Everything for fast local file searching
- **Magnet Search** - Search and manage magnet links
- **Push Notifications** - Bark push notifications for crawl tasks
- **Redis Caching** - Fast response with Redis cache
- **RESTful API** - Full Swagger API documentation

## Tech Stack

- ASP.NET Core 8.0
- PostgreSQL
- Redis
- HtmlAgilityPack (HTML parsing)
- Quartz (scheduled tasks)
- Docker

## Quick Start

### Docker Compose

```bash
docker-compose up -d
```

The app will be available at `http://localhost:9091`

### Manual

```bash
dotnet run
```

## Configuration

Key settings in `appsettings.json`:

| Setting | Description |
|---------|-------------|
| `Kestrel.Endpoints.Http.Url` | Listen address (default: `http://0.0.0.0:9091`) |

Environment variables for Docker:

| Variable | Description |
|----------|-------------|
| `DB_HOST` | PostgreSQL host |
| `DB_PORT` | PostgreSQL port |
| `DB_USER` | Database user |
| `DB_PASSWORD` | Database password |
| `DB_NAME` | Database name |
| `EVERYTHING_URL` | Everything HTTP server URL |
| `REDIS_HOST` | Redis host (optional) |

## API Documentation

Swagger UI is available at `/swagger` when the app is running.

Key endpoints:

- `POST /api/javlibrary/crawl` - Crawl JavLibrary
- `POST /api/javbus/crawl` - Crawl JavBus
- `POST /api/rename` - Rename video files
- `GET /api/filesearch` - Search local files
- `POST /api/tasks` - Manage crawl tasks

## Project Structure

```
JavLibraryCrawler/
├── Controllers/          # API controllers
├── Services/             # Business logic services
├── Models/               # Data models
├── Views/                # Razor views
├── wwwroot/              # Static files
├── FileRenameTool/       # Standalone file rename CLI tool
├── Docker*               # Docker configuration
└── docker-compose.yml    # Docker Compose config
```

## License

MIT
