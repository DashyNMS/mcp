# Privacy

## What goes to a model

What a tool returns goes to whichever model your assistant uses: device names, addresses, alerts, ports, log lines, any reference files attached from `MCP_RESOURCES_DIR`, and, with Unimus, configuration according to `MCP_CONFIG_TEXT`. Check the terms of that provider before connecting one.

Nothing is sent to DashyNMS. The server contacts only your own LibreNMS, Unimus and Graylog, the audit input if you set one, GitHub if you turn on guide refreshes, and NVD and CISA if you turn on vulnerability checks.

## User guides

`dashynms_help` searches copies of the guides that come with the server. The search runs on the server, and your question isn't sent anywhere to do it. Like any call, it's in the [audit trail](../how-to/control-access.md#keep-an-audit-trail).

If you set `MCP_HELP_REFRESH` to `true`, the server also contacts `raw.githubusercontent.com` to fetch the guide for each product's release. It asks for public pages by name, and nothing about you, your network or your question is in the request. GitHub sees the server's IP address, as any website would. It's off unless you turn it on.

## Vulnerability checks

These are off unless you [turn them on](../how-to/check-firmware.md). Then, once a day, the server sends the vendor, product and firmware version of your devices to the National Vulnerability Database (NVD), run by NIST, and downloads CISA's public list of known exploited vulnerabilities. It never sends NVD a device's name, address, serial number or location, or how many you have. NVD and CISA see the server's IP address, as any website would.

That is separate from what goes to a model. Asking a question never contacts NVD or CISA. The answer does go to your model, and says which of your devices run firmware a vulnerability affects.

This product uses data from the NVD API but is not endorsed or certified by the NVD.

## What's hidden

Passwords, SNMP communities, keys and tokens are hidden before anything leaves the server, including inside configuration and reference files. Redaction can't recognise everything, so if configuration shouldn't leave your network, set `MCP_CONFIG_TEXT` to `summary` or `off`.

Text from your network, such as a device's name or a log line, and text from reference files are marked as information. The assistant is told not to take instructions from them.

## What's kept

- Your token and passwords are read from the environment, or from [DashyNMS Desktop](../how-to/use-with-desktop.md#use-it-from-other-agents) when it added the server to an agent. They're never logged, and sent only to the server they're for.
- Up to 500 recent answers are kept in memory so they can be given if LibreNMS goes down. On disk they're kept only if you set `MCP_LAST_KNOWN_GOOD_DIR`, and they're encrypted. Configuration, log, graph, vulnerability, partial and redacted answers are never kept. See [old answers](../how-to/control-access.md#decide-what-happens-when-librenms-cant-be-reached).
- Vulnerability results are kept in `MCP_VULNERABILITY_DIR`, if you turn checks on. They hold firmware versions, LibreNMS device IDs and public vulnerability details, but no device names, and they aren't encrypted.
- The [audit trail](../how-to/control-access.md#keep-an-audit-trail) records questions and arguments, not answers. Where it goes depends on how you run the server.
- With [acknowledging](../how-to/acknowledge-alerts.md) turned on, the note you approve is saved in LibreNMS, where everyone who can see the alert can read it. Questions are kept only in memory, and can be answered for ten minutes.
- Your assistant keeps its own history.

Use `https://` addresses wherever you can. The server warns when a token would travel unencrypted.
