# Use it inside DashyNMS Desktop

DashyNMS on Windows, macOS and Linux comes with its own copy of this server. Intelligence uses it to answer questions with whichever provider you choose (ChatGPT, Codex, Claude Code, GitHub Copilot or Gemini).

- There is nothing to install or set up. The app starts its copy and gives it the connection you are signed in with.
- Your LibreNMS, Graylog and Unimus credentials stay in the app.
- The bundled copy is built without the HTTP transport, so it cannot listen on a port or be reached from the network.
- It updates with the app.
- Vulnerability answers come from the checks you turn on in the app. The bundled copy only reads those results, and never contacts NVD or CISA itself.
- It can also explain DashyNMS itself, from the bundled user guides.

Sensor limits, vulnerability checks, Unimus and Graylog come from the app's own settings, so the settings in this guide apply only to a server you run yourself.

To set up a provider and ask questions, see [Ask about your network with Intelligence](https://github.com/DashyNMS/desktop/wiki/Ask-about-your-network-with-Intelligence) in the Desktop guide.

DashyNMS Mobile runs the same lookups inside the app. See [its guide](https://github.com/DashyNMS/mobile/wiki/Ask-about-your-network-with-Intelligence).
