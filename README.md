<p align="center">
  <img src="https://dashynms.net/assets/img/favicon.svg" alt="" width="96" height="96">
</p>

<h1 align="center">DashyNMS MCP</h1>

<p align="center">
  <strong>Ask Claude about your LibreNMS network.</strong><br>
  For Claude Desktop, Claude Code, Codex, VS Code, Cursor and any other MCP client.
</p>

<p align="center">
  <a href="https://dashynms.net/mcp/">Website</a> ·
  <a href="https://github.com/DashyNMS/mcp/pkgs/container/mcp">Container image</a> ·
  <a href="https://github.com/DashyNMS/mcp/releases/latest">Release notes</a> ·
  <a href="https://github.com/DashyNMS/mcp/milestones">Roadmap</a>
</p>

---

Ask "What's alerting right now?", "How is the core switch doing?" or "What changed on this firewall since yesterday?", and your AI assistant answers from your own [LibreNMS](https://www.librenms.org/) server. Every answer comes with the evidence it's based on, and the server changes nothing unless you let it ask you first.

<p align="center">
  <img src="docs/images/chat-alerts.svg" width="560" alt="An example conversation. Asked what's alerting right now, the assistant calls active_alerts, lists three critical alerts on edge-rtr-02, ups-dc-a and fw-01, and suggests checking the UPS first. The next question asks what changed on fw-01 before the BGP drop.">
</p>

DashyNMS MCP is a [Model Context Protocol](https://modelcontextprotocol.io) server. It uses the same LibreNMS, Unimus and Graylog code as [DashyNMS desktop](https://github.com/DashyNMS/desktop) and [DashyNMS Mobile](https://github.com/DashyNMS/mobile) ([App Store](https://apps.apple.com/app/dashynms/id6761732613)), so all three work out health, alerts and neighbours the same way.

Releases are numbered by year and match desktop and mobile: 27.1 is the first of 2027, and follows 2.1. The [milestones](https://github.com/DashyNMS/mcp/milestones) show what's next.

## What you can ask

Name a device however you know it: hostname, display name, IP address or LibreNMS ID. If more than one device matches, the assistant gets the list and asks you which one you meant.

<p align="center">
  <img src="docs/images/chat-device-health.svg" width="420" alt="An example conversation. Asked how core-sw-01 is doing, the assistant calls device_health and answers that it has been up for 41 days, with CPU at 12% and memory at 58%. One port is over 80% busy and two of its 48 ports are down.">
</p>

### Devices and ports

- **Find anything.** Search by part of a name, an IP address or a MAC address, or list devices by status, device group or location: "which devices are down at the north site?" The server looks a MAC up in LibreNMS's ARP tables, so you find the router or switch that saw it. *(`find_device`, `list_groups_and_locations`)*
- **Is it OK?** One answer per device: whether it's up, down, disabled, ignored or not reported, its uptime and maintenance, open alerts, CPU, memory, the fullest storage, and any ports that are down or counting errors. *(`device_health`)*
- **What's on that port?** Its state, speed, VLANs, traffic, errors, discards and description, and the neighbour LibreNMS sees on it over LLDP or CDP. *(`port_status`)*
- **Everything else about a device.** Its inventory with models and serials, optical modules with their light levels and limits, VLANs with their tagged and untagged ports, MAC and ARP tables, PoE budget, wireless, BGP and OSPF, availability over periods from a day to a year, and its own IP addresses. Ask for only the parts you need. *(`device_details`)*
- **What's it connected to?** Every LLDP and CDP neighbour of a device, including ones that report it when it doesn't report them back. *(`device_neighbours`)*
- **What goes down with it?** The devices one depends on in LibreNMS and everything behind it, with which of those would be cut off and which have another way through. For a device that's down, whether the fault is its own or above it. It uses the parents set in LibreNMS. *(`device_dependencies`)*
- **Where is this plugged in?** Follow a MAC or IP address to the switch and edge port it's on, with the port's description, VLAN and state, and the switches in between. The trace skips ports that link to other switches, and if more than one port could be the answer it lists them instead of guessing. *(`trace_endpoint`)*
- **Show me the graph.** A device's, a port's or a single sensor's LibreNMS graph, as an image in the chat. That covers traffic, CPU, memory, ping, temperatures and the rest, a port's errors, discards or PoE power, or one temperature or optic on its own scale. Choose a period from the last hour to the last year, or any two times. *(`graph`)*

### The whole network

- **How's the network?** The dashboard's numbers in one call: devices up and down, where the outages are, alerts by severity, and ports down or counting errors. Then the busiest ports, the ports counting the most errors, and the devices with the most traffic or the most port problems. *(`network_overview`, `top_interfaces`, `top_errors`, `top_devices`)*
- **Is anything running hot?** Temperatures, fans, optical power, voltages and other sensors, for one device or across the network, worst first. The server rates them the same way as DashyNMS's Health tab. *(`device_sensors`, `health_overview`)*
- **Is routing healthy?** Every BGP session on the network with its peer, AS, state and uptime, those that are down or have just reset first. Then OSPF neighbours that aren't full, and every VRF. *(`routing_overview`)*
- **How busy are our uplinks?** The traffic, errors and down ports of a LibreNMS port group added up, then its ports, problems first. Or every port group, to see which needs a look. *(`port_groups`)*
- **How's the Wi-Fi?** Every controller, access point and radio link with its access points, clients, weakest signal and errors. Devices that are down or outside their limits come first, then the worst signal or the most errors. *(`wireless_overview`)*
- **Is LibreNMS keeping up?** Whether each poller is reporting and has time for its devices, which poller groups nothing is polling, and which devices are overdue a poll. Devices that are down are kept apart, because that isn't the poller's fault. Needs LibreNMS 26.4 or later. *(`poller_status`)*
- **Is our firmware vulnerable?** Which devices run firmware that a published CVE covers, known exploited ones first, or which devices one CVE affects. Every answer says how many devices the check settled, when, and how many it couldn't. It reads the results of a daily check that's [off until you turn it on](#vulnerability-checks). *(`firmware_vulnerabilities`)*
- **What happened across the network?** The event log and alert log for every device over any window, newest first: "anything reboot today?" Filter by type, severity, device, group or location. *(`network_events`)*
- **What did the logs say?** With Graylog connected, search its messages across the network or from one device, over any window of up to 31 days: "any errors from the core switches overnight?" You get the exact count and the messages over time first, then the busiest sources, levels and applications, and the newest lines. Narrow it by text, device, severity or stream. *(`search_logs`)*

### Alerts and changes

- **What's alerting, and what alerted?** Every open alert, grouped by device and newest first, or every alert raised in a window, including ones that have since recovered: "what fired overnight?" Narrow it to a severity, a device, a device group or a location. *(`active_alerts`)*
- **Why did it fire, and what are we alerting on?** For any open or acknowledged alert, you get what the rule matched and the values that tripped it, the rule's condition and procedure, and how often it fired on that device in the last 30 days. That tells a one-off from a flapping alert. For the rules themselves, you get what each one watches for, what it applies to, its template, and which rules are noisiest. *(`alert_details`, `alert_rules`)*
- **What happened to this device, and what changed?** A device's event log, alert changes and outages for any window, such as "the last 6 hours", "since Friday" or "between 2 and 4 last night". With Unimus and Graylog connected, you also get the config diff for a change inside that window and the messages the device sent. *(`device_events`, `what_changed`)*
- **What's configured, and what changed?** With Unimus connected, read a device's newest config backup or any earlier one, compare any two, and list every device whose config changed in a window. The server redacts secrets first, you can choose to send no config text at all, and it tells you when a device's backups have stopped. *(`config_backup`, `config_diff`, `recent_config_changes`)*

### Help and starting points

- **How do I do that in DashyNMS?** Answers how-to questions about DashyNMS Desktop, DashyNMS Mobile and this server from their user guides, and names the product and release each answer describes. It doesn't need LibreNMS. *(`dashynms_help`)*
- **Where do I start?** Four prompts in your client's prompt menu take the assistant through the right tools in order: *Network status*, *Investigate this device*, *Morning check: what's down and why* and *What changed before this alert?* Point [`MCP_RESOURCES_DIR`](#your-own-reference-files) at a folder of your own runbooks, naming conventions or site notes, and your client can attach those too.

Long lists come back a page at a time, so a broad question still gets a complete answer. A window can reach back up to a month. On a busy network, a filter such as an event type lets the answer look further back through the logs. When the server couldn't read a whole window, the answer says which part is missing.

With [acknowledging](docs/guide/how-to/acknowledge-alerts.md) turned on, "acknowledge that, I'm looking into it" works too. The server shows you exactly what it would acknowledge, and does it only when you say yes. *(`acknowledge_alert`, off by default)*

## Safe by design

- **It only reads, unless you say otherwise.** No tool changes anything until you turn on [acknowledging alerts](docs/guide/how-to/acknowledge-alerts.md), and then a person has to approve each one. Give it the token of a read-only LibreNMS user as well, so LibreNMS itself would refuse a change. Do the same for Unimus and Graylog.
- **Secrets stay out of answers.** Before anything leaves the server, it redacts SNMP communities, passwords and hashes, RADIUS, TACACS, IPsec, NTP and OSPF keys, API and licence keys, private keys, and pfSense, OpenWrt and Brocade secrets, including secrets inside base64-encoded config. The rules were checked by hand against real backups from eleven vendor types.
- **Text from your network is treated as data.** Device names, port descriptions, log lines and config text never appear as the server's own words, and the server tells the assistant not to take instructions from them.
- **Answers stay small.** Every result is capped, at 16 KB by default, and says when something was left out.
- **Answers have a fixed shape.** Every tool declares an output schema and returns its result both as structured content and as the same JSON in text, so a client can rely on the field names.
- **Every call is logged.** One line per tool call records who asked for what and how it went, with secrets redacted and nothing from the answer. See [the audit trail](#the-audit-trail).
- **You choose the tools.** Turn any of them off with `MCP_TOOLS_DENY`, or list the only ones to offer in `MCP_TOOLS_ALLOW`.
- **Your servers aren't flooded.** By default the server sends at most 8 requests at once to each of LibreNMS, Unimus and Graylog, however many questions arrive together.
- **Tokens stay with you.** The server reads them from the environment, never logs them, and sends each one only to the service it belongs to. Use https:// for every service you can. At startup the server warns about any service on plain http, where its token or password would cross the network unencrypted.

Whatever a tool returns still goes to the model your client uses. Config backups and diffs are redacted, but they're still your configuration. If it shouldn't leave your network, set `MCP_CONFIG_TEXT=summary` to answer "did it change, when, and by how much?" without any config text, or `off` to return nothing from Unimus.

## What you need

- A LibreNMS server you can reach, with its API turned on.
- An API token for a **read-only** LibreNMS user. In LibreNMS, open the settings menu, then **API → API Tokens**, and create one for that user.
- Docker, a [standalone program](#without-docker), or the .NET 11 SDK to build from source.
- Optionally, Unimus 1.7 or later for config backups and diffs, and Graylog 2.1 or later (tested up to 7.2) for log messages.

For network-wide sensor questions such as "is anything running hot?", give that user LibreNMS's global read role or, on versions with custom roles, the `sensor.view` permission. LibreNMS only gives its network-wide sensor list to those users. Without it, `device_sensors` still works, and `health_overview` reads devices one at a time instead. It reads up to 25 devices in a device group or location in full, and a larger scope for about 20 seconds at a time, alerting devices first. The answer says how many devices it covers, and asking again within a few minutes carries on from there. The server notices a new permission within 10 minutes.

## Get it

The container image is the easiest way. It's about 45 MB to pull, built for amd64 and arm64, runs as a non-root user and has no shell:

```bash
docker pull ghcr.io/dashynms/mcp:latest
```

| Tag | What it is |
| --- | --- |
| `latest` | The newest release |
| `27.1`, `27.1.0` | A release and its fixes, or one exact release. Pin one of these to update only when you choose. |
| `nightly` | Last night's build of `main` |
| `edge` | The newest build of `main`, from every change. It may not work. |
| `27.1.0-nightly.4`, `27.1.0-edge.12` | One exact build |
| `sha-abc1234` | One exact commit |

A pinned tag never moves to the next release, so `2.0` and `2.1` stay where they are. To move from one to 27.1, read [what's changed](docs/releases/27.1.0.md), then change the tag to `27.1`.

Docker keeps using the copy it already has. To update, run the same `docker pull` again and restart your client.

### Without Docker

Every release, nightly and edge build on the [releases page](https://github.com/DashyNMS/mcp/releases) has a self-contained program for each platform, with nothing else to install. Download the archive for yours, check it against `SHA256SUMS`, and unpack it anywhere.

| Platform | Archive |
| --- | --- |
| Windows | `dashynms-mcp-<version>-win-x64.zip`, `-win-arm64.zip` |
| macOS | `dashynms-mcp-<version>-osx-arm64.tar.gz` (Apple silicon), `-osx-x64.tar.gz` (Intel) |
| Linux | `dashynms-mcp-<version>-linux-x64.tar.gz`, `-linux-arm64.tar.gz` (glibc; on Alpine use the image) |

```bash
sha256sum --check --ignore-missing SHA256SUMS      # on macOS: shasum -a 256 --check --ignore-missing SHA256SUMS
gh attestation verify dashynms-mcp-*.tar.gz --repo DashyNMS/mcp   # optional: that it was built here
```

The macOS builds are signed and notarised. The Windows builds aren't signed yet, so SmartScreen may ask the first time you run one. The program reads its settings from the environment and speaks stdio or HTTP, just like the image.

To build it yourself from source, see the [developer guide](docs/DEVELOPMENT.md).

## Set it up

Your MCP client starts the server and talks to it over stdin and stdout, so Docker needs `-i`. The examples here are for Claude. The [user guide](docs/guide/how-to/connect-a-client.md) also covers Codex, VS Code, Cursor and other clients. To share one server between several people instead, [run it over HTTP](#share-it-over-http).

### Claude Code

A bare `-e NAME` in the Docker command passes the value through from Claude Code, so the token stays out of the Docker command:

```bash
claude mcp add dashynms -e LIBRENMS_URL=https://librenms.example.net -e LIBRENMS_TOKEN=your-token -- docker run -i --rm -e LIBRENMS_URL -e LIBRENMS_TOKEN ghcr.io/dashynms/mcp:latest
```

### Claude Desktop

Put your settings in an env file outside any repository, one `NAME=value` per line with no quotes. Then open **Settings → Developer → Edit Config** and add this to `claude_desktop_config.json`:

```json
{
  "mcpServers": {
    "dashynms": {
      "command": "docker",
      "args": ["run", "-i", "--rm", "--env-file", "C:\\path\\to\\dashynms.env", "ghcr.io/dashynms/mcp:latest"]
    }
  }
}
```

With a [standalone program](#without-docker), `command` is the program's full path, there are no `args`, and the settings go in `env`:

```json
{
  "mcpServers": {
    "dashynms": {
      "command": "C:\\path\\to\\dashynms-mcp.exe",
      "env": { "LIBRENMS_URL": "https://librenms.example.net", "LIBRENMS_TOKEN": "your-token" }
    }
  }
}
```

Quit Claude Desktop completely from the tray icon, not just the window, and open it again. It reads the file only at startup, and while it's running it can overwrite changes you make to the file.

### When it starts

The server checks its settings and tests your LibreNMS address and token before it answers anything. If something's wrong, it stops and prints one plain line on stderr. Claude Desktop shows that line under **Settings → Developer**.

It doesn't test Unimus or Graylog at startup. If one of them can't be reached, the tools that use it say so, and `what_changed` still returns everything else.

### Self-signed or internal CA certificates

The server can't ask you whether to trust a certificate. If yours doesn't pass the normal checks, startup stops and prints the certificate's subject, issuer, dates and fingerprint. Check the fingerprint against your server's own certificate, then add it to `LIBRENMS_TRUSTED_CERTS`. The server trusts only that exact certificate, so add the new one when it's renewed. No setting trusts every certificate.

## Settings

Every setting is an environment variable. Only `LIBRENMS_URL` and `LIBRENMS_TOKEN` are required, and you don't need those either when `MCP_TOOLS_ALLOW` is just `dashynms_help`.

### LibreNMS

| Variable | Default | What it's for |
| --- | --- | --- |
| `LIBRENMS_URL` | | **Required.** Your LibreNMS address. The API URL (`.../api/v0`) works too. |
| `LIBRENMS_TOKEN` | | **Required.** A read-only user's API token. |
| `LIBRENMS_WRITE_TOKEN` | | The API token of a different user, who may acknowledge alerts. Only for `MCP_ENABLE_WRITES`. |
| `LIBRENMS_BACKUP_URL` | | Another address for the same server, used when the main one doesn't answer |
| `LIBRENMS_TRUSTED_CERTS` | | SHA-256 fingerprints of certificates to trust when the normal checks reject them, comma-separated |
| `LIBRENMS_TIMEOUT` | `30` | Request timeout in seconds, at least 5, for LibreNMS, Unimus and Graylog |
| `LIBRENMS_TIMESTAMPS_UTC` | `true` | Whether LibreNMS stores times in UTC. Leave it on with Docker, because the image has no time zone data. |

### Unimus and Graylog

| Variable | Default | What it's for |
| --- | --- | --- |
| `UNIMUS_URL`, `UNIMUS_TOKEN` | | Turn on the config tools and config diffs in `what_changed`. Set both or neither. |
| `MCP_CONFIG_TEXT` | `full` | How much config the tools return: `full` (redacted text), `summary` (when it changed and how many lines, no text), or `off` (nothing from Unimus) |
| `UNIMUS_MY_DOMAIN` | | LibreNMS's discovery domain (its `mydomain` setting), such as `example.net`. Set it when LibreNMS knows devices by short names like `core-sw1` and Unimus knows them as `core-sw1.example.net`, so the config tools and `what_changed` can match them. Unset, matching is unchanged. A value that isn't a domain name stops the server at startup. |
| `UNIMUS_TRUSTED_CERTS` | | As `LIBRENMS_TRUSTED_CERTS`, for Unimus |
| `GRAYLOG_URL`, `GRAYLOG_USERNAME`, `GRAYLOG_PASSWORD` | | Turn on `search_logs` and Graylog messages in `what_changed`. With an access token, the token is the username and the password is `token`. |
| `GRAYLOG_VERSION` | `2.1` | `2.1` for Graylog 2.1 and newer, including 6.x and 7.x (tested on 7.2). `2.0` only for Graylog 2.0. |
| `GRAYLOG_QUERY_FIELD` | `source` | The Graylog field matched against a device's addresses, as LibreNMS's `graylog.query_field` |
| `GRAYLOG_MATCH_ANY_ADDRESS` | `false` | Also match a device's messages on every address on its interfaces, as LibreNMS's and DashyNMS desktop's "match any address" do. Turn it on when devices log from a VLAN or loopback address rather than the one LibreNMS polls. |
| `GRAYLOG_TRUSTED_CERTS` | | As `LIBRENMS_TRUSTED_CERTS`, for Graylog |

### Sharing over HTTP

| Variable | Default | What it's for |
| --- | --- | --- |
| `MCP_TRANSPORT` | `stdio` | `stdio`, where the client starts the server, or `http` to [share one server](#share-it-over-http) |
| `MCP_HTTP_TOKENS` | | **Required with `http`.** The bearer tokens that may use the server, as `label:token` separated by commas. A label is up to 50 letters, digits, dots, hyphens or underscores, and names the token's owner in the audit trail. Tokens need at least 32 characters. |
| `MCP_HTTP_PORT` | `8080` | The port to listen on |
| `MCP_HTTP_ADDRESS` | `127.0.0.1` | The IP address to listen on, or `*` for every address. The container image uses `*`. |
| `MCP_HTTP_ALLOWED_ORIGINS` | | `Origin` header values to accept, such as `https://tools.example.net`, for a client that sends one. The server refuses every other request that has an `Origin`. This doesn't let web pages call the server, because there's no CORS support. |

### Tools, limits and the audit trail

| Variable | Default | What it's for |
| --- | --- | --- |
| `MCP_TOOLS_ALLOW` | | Offer only these tools, by name and comma-separated, such as `find_device,device_health`. Unset, every tool that only reads is on. |
| `MCP_TOOLS_DENY` | | Turn these tools off, by name and comma-separated. `config_backup,config_diff,recent_config_changes,what_changed` turns off every tool that can return something from Unimus. This wins over `MCP_TOOLS_ALLOW`. A tool that's off isn't listed and can't be called. A name that isn't a tool stops the server at startup, and the startup log lists the tools that are on. |
| `MCP_ENABLE_WRITES` | `off` | Set it to `ack` to offer `acknowledge_alert`, which acknowledges an alert once a person approves it. It needs `LIBRENMS_WRITE_TOKEN`. See [Acknowledge alerts](docs/guide/how-to/acknowledge-alerts.md). |
| `MCP_MAX_CONCURRENT_REQUESTS` | `8` | The most requests in flight to each of LibreNMS, Unimus and Graylog (1 to 256). Others wait their turn, and the wait never counts towards `LIBRENMS_TIMEOUT`. A call that waited a second or more says so in its result's `throttling`, so the assistant can slow down. |
| `MCP_RATE_LIMIT_PER_MINUTE` | `0` | The most tool calls each client may make in any minute (up to 10000), or `0` for no limit. Over HTTP, each token is a client. The server doesn't run a call over the limit, and its result says how long to wait. |
| `MCP_MAX_RESULT_BYTES` | `16384` | The most JSON one tool call returns. The server sends it twice, as text and as structured content, so a message can be up to about twice this size. |
| `MCP_HELP_REFRESH` | `false` | Whether `dashynms_help` may fetch the user guides for each product's release from `raw.githubusercontent.com`. When it's off, the tool uses the copies that come with the server. The request carries nothing about your network or the question, though GitHub sees this server's IP address, as any website would. |
| `AUDIT_GELF_URL` | | A Graylog GELF input that also gets [the audit trail](#the-audit-trail). Use `https://` or `http://` for a GELF HTTP input (`/gelf` unless you give a path), or `udp://` for a GELF UDP input (port 12201 unless you give one). |
| `AUDIT_GELF_TRUSTED_CERTS` | | As `LIBRENMS_TRUSTED_CERTS`, for `AUDIT_GELF_URL` |

### Vulnerability checks

| Variable | Default | What it's for |
| --- | --- | --- |
| `MCP_VULNERABILITY_CHECKS` | `off` | Set it to `accept-nvd-disclosure` to compare your devices' firmware with NIST's National Vulnerability Database (NVD) once a day. That sends NVD each vendor, product and firmware version you run, never a device's name or address, and downloads CISA's public list of known exploited vulnerabilities. Questions only read the stored results. |
| `MCP_VULNERABILITY_DIR` | | The full path of a folder this server can write to, for the results. It's needed when checks are on. In Docker, use a folder in a volume, such as `/data`. |

This product uses data from the NVD API but is not endorsed or certified by the NVD.

### Kept answers and reference files

| Variable | Default | What it's for |
| --- | --- | --- |
| `MCP_LAST_KNOWN_GOOD` | `true` | Whether to give [the last known answer](#when-librenms-cant-be-reached), marked as stale, when LibreNMS can't be reached |
| `MCP_LAST_KNOWN_GOOD_HOURS` | `24` | How old that answer may be (1 to 168 hours) |
| `MCP_LAST_KNOWN_GOOD_DIR` | | A full folder path where the server also keeps those answers, encrypted, so they survive a restart. In the container, mount a volume at `/data` and set this to `/data`. |
| `MCP_RESOURCES_DIR` | | A full folder path of [reference files](#your-own-reference-files) to offer as resources. A folder that doesn't exist stops the server at startup. |

### Sensor limits

The server can use its own sensor thresholds, and decide whether they override LibreNMS's sensor limits, through the `MCP_DBM_*`, `MCP_SIGNAL_*`, `MCP_TEMPERATURE_*`, `MCP_FAN_SPEED_*` and `MCP_OVERRIDE_SENSOR_LIMITS` settings. See [Host sensor thresholds](docs/DEVELOPMENT.md#host-sensor-thresholds). When they're unset, the server uses its standard defaults.

## Optional features

### Your own reference files

Point `MCP_RESOURCES_DIR` at a folder of runbooks, naming conventions, site lists or notes on what normal looks like. Each file then appears in your client as a resource it can attach. In the container, mount the folder read-only:

```bash
docker run -i --rm --env-file dashynms.env -e MCP_RESOURCES_DIR=/resources -v /srv/dashynms/resources:/resources:ro ghcr.io/dashynms/mcp:latest
```

- The server offers Markdown, text, CSV, JSON and YAML files in UTF-8, up to 128 KB each and 200 in all, in folders up to eight deep. It skips hidden files and links, so a Kubernetes ConfigMap needs its files mounted with `subPath`.
- It reads each file as it is when asked for it, never writes to it, and redacts it like a tool's result. Over HTTP, everyone with a token can read them.
- Each file is marked as data, not instructions, both where it's listed and where it's read.

### When LibreNMS can't be reached

If LibreNMS can't be reached, a question asked before gets its last good answer, for up to a day. The result carries `stale: true`, `as_of` with when it was true, and `stale_reason`. Its summary says so too, and the server tells the assistant to pass that on. A question that hasn't been asked before with the same arguments gets a plain error.

- The server keeps only finished answers. It never keeps a partial answer or one that had anything redacted, and it never keeps config, log or graph answers (`config_backup`, `config_diff`, `recent_config_changes`, `what_changed`, `search_logs` and `graph`).
- A refused token clears every kept answer. A question that LibreNMS now refuses, or answers with "no such device", clears its own.
- The server keeps the 500 most recently used answers in memory. With `MCP_LAST_KNOWN_GOOD_DIR` set, it also keeps them on disk, encrypted with a key made from the LibreNMS token and this server's settings. Another account or configuration can't read them, and neither can someone who only has the folder. They belong to one build of the server, so an update starts afresh.
- With answers on disk, the server starts even while LibreNMS can't be reached, though never with a refused token or an untrusted certificate. `/ready` still answers `503` meanwhile, because it reports on LibreNMS.

### The audit trail

Every tool call writes one line of JSON to stderr, beside the server's other logs, however the call ends:

```json
{"event":"tool_call","time":"2026-11-24T09:30:00.123Z","transport":"stdio","client_name":"claude-ai","client_version":"1.0","tool":"find_device","arguments":{"query":"core"},"status":"ok","result_bytes":412,"duration_ms":38}
```

| Field | What it holds |
| --- | --- |
| `time` | When the call arrived, in UTC |
| `transport` | `stdio` or `http` |
| `token_label` | Over HTTP, the label of the token used, never the token |
| `client_name`, `client_version` | What the MCP client calls itself. A client can send anything here, so it doesn't prove who called. |
| `tool` | The tool asked for |
| `arguments` | The arguments that tool takes, with anything that looks like a secret and the server's own credentials redacted. Text over 256 characters is recorded as its length. |
| `undeclared_arguments` | How many other arguments were sent. Their names and values aren't recorded. |
| `status` | `ok`, `stale` (the last known answer, because LibreNMS couldn't be reached), `error` (the tool couldn't answer), `rejected` (no such tool, a tool that's off, arguments that don't fit, or a call that couldn't be read), `rate_limited`, `cancelled`, `failed` or `awaiting_approval` (the person was asked, and nothing has been done) |
| `approval` | Only for `acknowledge_alert`: `approved`, `refused` or `not_possible` (the client can't ask) |
| `result_bytes` | The size of the result: its text in UTF-8, plus any image |
| `duration_ms` | How long the call took |

An acknowledgement leaves two entries: one when the person is asked, and one with their answer and how it went.

With `AUDIT_GELF_URL` set, entries also go to Graylog as GELF messages with the same fields (`_tool`, `_token_label`, `_arguments` as JSON text, and so on). Delivery is best effort and never holds up a call. If Graylog can't keep up or can't be reached, the server logs that once and carries on, and stderr still has every entry.

If nothing reads stderr, up to 1000 entries queue. After that, the server drops entries rather than hold up a call, and puts `{"event":"audit_lost","count":…}` before the next line that gets through, with the number lost.

A request the server refuses before it becomes a tool call leaves no entry. That covers a missing or invalid token, a message that isn't valid MCP, and a protocol version the server doesn't support.

The trail never records what a tool returned. Arguments still name your devices and show what was searched for, so treat the trail like any other log of your network.

## Share it over HTTP

One server can answer a whole team over MCP's Streamable HTTP transport. Give each person or client their own token, so the [audit trail](#the-audit-trail) shows who asked and you can revoke one token without changing the rest:

```bash
openssl rand -hex 32   # once per person
docker run -d --name dashynms-mcp --restart unless-stopped -p 127.0.0.1:8080:8080 --env-file dashynms.env ghcr.io/dashynms/mcp:latest
```

Put this in `dashynms.env`, and make sure only its owner can read it:

```
LIBRENMS_URL=https://librenms.example.net
LIBRENMS_TOKEN=your-token
MCP_TRANSPORT=http
MCP_HTTP_TOKENS=alice:<alice's token>,bob:<bob's token>
```

The server speaks plain HTTP, so put a reverse proxy with TLS in front of it and don't publish the port itself. With Caddy, this is the whole configuration:

```
mcp.example.net {
    reverse_proxy 127.0.0.1:8080
}
```

With nginx, turn buffering off, because answers are streamed:

```nginx
location / {
    proxy_pass http://127.0.0.1:8080;
    proxy_http_version 1.1;
    proxy_set_header Host $host;
    proxy_buffering off;
    proxy_read_timeout 300s;
}
```

Then point each client at `/mcp` with its token. In Claude Code:

```bash
claude mcp add --transport http dashynms https://mcp.example.net/mcp --header "Authorization: Bearer <alice's token>"
```

- Everything except the two probes needs a token. Without a valid one, the server answers `401` and runs no tool.
- `/health` answers `ok` while the server is running. `/ready` answers `ready`, or `503` when LibreNMS doesn't respond. Neither needs a token or reveals anything else. The server checks LibreNMS at most once every 15 seconds, however often `/ready` is called, and that check doesn't count towards `MCP_MAX_CONCURRENT_REQUESTS`.
- Everyone gets the same tools and sees what the server's own LibreNMS, Unimus and Graylog accounts can see. A token is permission to use the server, not a LibreNMS login.
- `MCP_RATE_LIMIT_PER_MINUTE` counts each token's calls separately, across all its sessions.
- Each token can have 64 requests open at once, streams included. Past that, the server answers `429`.
- The image has no shell or `curl` for a Docker `HEALTHCHECK`, so point your proxy's or orchestrator's HTTP check at the probes.
- To change tokens, change the setting and restart. There's no OAuth support yet.

## Help and feedback

- The [user guide](docs/guide/README.md) covers installing, connecting an assistant, sharing the server with a team and troubleshooting.
- [Help and support](https://dashynms.net/mcp/support/) on the website covers setting it up and answers common questions.
- Found a bug or have an idea? [Open an issue](https://github.com/DashyNMS/mcp/issues). Planned work is tracked there too, under the [milestones](https://github.com/DashyNMS/mcp/milestones).

## Contributing and accessibility

[CONTRIBUTING.md](CONTRIBUTING.md) explains how to report problems, propose changes and validate them. [ACCESSIBILITY.md](ACCESSIBILITY.md) covers barriers and supported environments, and [the code of conduct](CODE_OF_CONDUCT.md) covers how to take part in the community. Report vulnerabilities privately, as [SECURITY.md](SECURITY.md) describes. Technical notes are in the [developer guide](docs/DEVELOPMENT.md).

---

<sub>DashyNMS isn't affiliated with LibreNMS, Graylog, Unimus or Anthropic. LibreNMS, Graylog, Unimus and Claude are trademarks of their respective owners.<br>
Project-owned code and assets are MIT licensed; see [LICENSE](LICENSE) and [notices](NOTICES.md). The container image carries both, plus its dependencies' licences in `/app/third-party`.</sub>
