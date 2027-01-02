# Ask good questions

Ask in your own words. The assistant picks the tools. Name the device, site, port or time you mean, and you'll get a quicker and more exact answer.

| You want to know | Try asking |
| --- | --- |
| What needs attention | "What's alerting right now?" or "What fired overnight?" |
| Whether something is all right | "How is core-sw1 doing?" |
| Why an alert fired | "Why is the uplink alert open, and how often has it happened this month?" |
| What changed | "What changed on edge-fw1 between 2 and 4 last night?" |
| Where something is plugged in | "Which port is 192.0.2.117 on?" |
| What a fault would take with it | "If dist-sw1 goes down, what goes with it?" |
| Where a fault really is | "Is branch-sw1 down, or just behind something that is?" |
| What's busy or failing | "Which ports are counting the most errors?" |
| What's running hot | "Are any sensors near their limits at the north site?" |
| A group of ports | "How much traffic is on our uplinks, and is one down?" |
| How the Wi-Fi is doing | "How many wireless clients are there, and which link has the worst signal?" |
| Whether graphs are up to date | "Is LibreNMS keeping up with polling?" |
| Whether an optic is failing | "Which optics are closest to their limits?" or "Show me core-sw1's transceivers." |
| Whether a port drops packets | "Is port 1/1/49 on core-sw1 discarding anything?" |
| A trend | "Show me core-sw1's traffic for the last week." |
| What the logs say | "Any errors from the access switches since Friday?" (with Graylog) |
| What a config says | "What changed in edge-fw1's config this week?" (with Unimus) |
| How to do something in DashyNMS | "How do I pin a sensor to my dashboard in Desktop?" Name Desktop, Mobile or the MCP server. |

You can name a device by hostname, display name, address or LibreNMS ID. If more than one matches, the assistant is told which and asks you.

## Read the answer

- **Part is missing.** When something couldn't be read, or a window was too busy to read in full, the result says which part. Ask about a shorter time, one device or one kind of event.
- **A sensor answer covers only some devices.** Without [global read](../reference/permissions.md#see-every-sensor), devices are read one by one for about 20 seconds. Ask again within a few minutes to carry on.
- **A wireless answer says devices weren't read.** LibreNMS lists wireless readings one device at a time, so a large network can take more than one question. Ask again within a few minutes to carry on.
- **It's marked stale.** LibreNMS couldn't be reached, so this is the last good answer, with its time. See [old answers](control-access.md#decide-what-happens-when-librenms-cant-be-reached).
- **A value is unknown.** An optic with no reading, a discard count that was reset or a port without PoE history isn't zero. LibreNMS has nothing to report for it.
- **Nothing was found.** Check with the same account in LibreNMS. The assistant sees only what that account can see.

Answers can be wrong. Check LibreNMS before acting on one.
