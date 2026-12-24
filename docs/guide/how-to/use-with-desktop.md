# Use it inside DashyNMS Desktop

DashyNMS on Windows, macOS and Linux comes with its own copy of this server. Intelligence uses it to answer questions with whichever provider you choose (ChatGPT, Codex, Claude Code, GitHub Copilot or Gemini).

- There is nothing to install or set up. The app starts its copy and gives it the connection you are signed in with.
- Your LibreNMS, Graylog and Unimus credentials stay in the app.
- The bundled copy is built without the HTTP transport, so it cannot listen on a port or be reached from the network.
- It updates with the app.
- Vulnerability answers come from the checks you turn on in the app. The bundled copy only reads those results, and never contacts NVD or CISA itself.
- It can also explain DashyNMS itself, from the bundled user guides.

## Use it from other agents

DashyNMS Desktop can also add its copy to agents on the same computer, such as Claude Code, Claude Desktop, Codex, GitHub Copilot CLI, Cursor, VS Code and Antigravity. Open **Settings → Intelligence → Other agents** in the app.

- **No credentials in the agent's settings.** They hold the server's path and an address on this computer to ask. The server gets your connection from the app when it starts, and keeps it in memory only.
- **DashyNMS has to be open and signed in.** Otherwise the tools say why they can't answer. They work again once it is, without restarting the agent.
- **The app's settings apply.** Config backups, web search, sensor limits and your sign-in are the app's, and a change reaches the agent straight away.
- **Web search is up to the agent.** With **Allow web search** off, the server asks the agent not to put your network's data in web searches, but it can't stop one that does. Turn web search off in the agent to be sure.
- **Only your user account can ask.** Another user of the computer can't get your connection. Any program you run yourself could, as it could read your other files, so only add agents you trust. On Windows, an agent run as administrator can connect only if DashyNMS is too.
- **Not in a container or on another computer.** The agent and DashyNMS must run on the same computer. An agent inside WSL, a container or a remote session can't reach the app.

What the tools return goes to the agent's own provider. See [Privacy](../reference/privacy.md).

## Settings

Sensor limits, vulnerability checks, Unimus and Graylog come from the app's own settings, so the settings in this guide apply only to a server you run yourself.

To set up a provider and ask questions, see [Ask about your network with Intelligence](https://github.com/DashyNMS/desktop/wiki/Ask-about-your-network-with-Intelligence) in the Desktop guide.

DashyNMS Mobile runs the same lookups inside the app. See [its guide](https://github.com/DashyNMS/mobile/wiki/Ask-about-your-network-with-Intelligence).
