# Qiling TG Support

Self-hosted Telegram community support, ticket intake, text/OCR moderation rule evaluator, and FAQ knowledge-base service (.NET 8 Minimal API + embedded Web Console).

## Features

- Constant-time `X-Telegram-Bot-Api-Secret-Token` webhook verification and update-ID deduplication (`POST /telegram/webhook`)
- Configurable regex anti-spam moderation engine for chat messages and OCR-extracted image text (`POST /api/moderation/evaluate`)
- JSON-backed FAQ & troubleshooting knowledge base with instant search (`GET /api/kb/search`)
- Lightweight support ticket workflow (`GET/POST /api/tickets`, `POST /api/tickets/{id}/resolve`, `/ticket <summary>` from Telegram)
- Rate-limited HTTP ingress with security headers and sanitized structured console logging

## Quick Start

```bash
cp .env.example .env
dotnet run --project src/QilingTgSupport.Server/QilingTgSupport.Server.csproj
# Open http://127.0.0.1:8095/
```

## License

Apache License 2.0 — see [LICENSE](./LICENSE).
