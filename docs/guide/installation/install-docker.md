# Run it with Docker

The container image runs on Intel, AMD and ARM computers. It's about 45 MB to download.

```bash
docker pull ghcr.io/dashynms/mcp:latest
```

Your assistant starts the container for you, so there's nothing to leave running. Continue with [Connect your assistant](../how-to/connect-a-client.md). To run one copy for several people, see [Share one server over HTTP](../how-to/share-over-http.md).

## Choose a version

| Tag | What it is |
| --- | --- |
| `latest` | The newest release |
| `2.0`, `2.0.0` | A release line, or one exact release |
| `nightly` | Last night's build, with newer features |
| `edge` | A build of every change; it may not work |

## Update

Docker keeps using the copy it has. Pull again, then restart your assistant:

```bash
docker pull ghcr.io/dashynms/mcp:latest
```
