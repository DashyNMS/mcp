# Acknowledge alerts

The assistant can acknowledge an alert for you, with a note, after you approve it. This is the only thing the server can change, and it's off until you turn it on.

## Turn it on

1. In LibreNMS, create a second user who may acknowledge alerts. [Accounts and permissions](../reference/permissions.md#acknowledge-alerts) says what it needs.
2. Create an API token for that user.
3. Set `LIBRENMS_WRITE_TOKEN` to the token and `MCP_ENABLE_WRITES` to `ack`.
4. If you use `MCP_TOOLS_ALLOW`, add `acknowledge_alert` to it.
5. Restart the server.

`LIBRENMS_TOKEN` stays read-only and is still used for everything else. The two tokens must be different.

This isn't available through DashyNMS Desktop, which can acknowledge alerts itself.

## Acknowledge one

1. Ask, for example, "acknowledge the CPU alert on core-sw1, I'm looking into it".
2. Your assistant's app shows a question from the server, with the device, the alert, what it covers and the note.
3. Tick **Acknowledge it** and accept.

The server then reads the alert back from LibreNMS, so the answer says what really happened. The alert stays acknowledged until it clears.

Declining, closing the question or leaving the box clear changes nothing. You have ten minutes to answer, and each approval works once.

## What it covers

LibreNMS 26.10 and later usually acknowledges every open fault of a rule on a device together, such as all the cores of one processor alert. The question says how many and names up to ten. If more join before you answer, nothing is acknowledged and the assistant has to ask again.

## If you aren't asked

Your assistant's app must support MCP elicitation, which is how a server asks a question. If it doesn't, the answer shows what would have been acknowledged and nothing is changed. Acknowledge it yourself in LibreNMS or DashyNMS.

Some apps can answer these questions automatically. Leave that off for this server, or you won't be the one approving.

## Who acknowledged it

LibreNMS records the user whose token was used, not you. The [audit trail](control-access.md#keep-an-audit-trail) records which client asked, over HTTP whose token it used, the alert's ID, the note, and whether it was approved. It doesn't record the question itself.
