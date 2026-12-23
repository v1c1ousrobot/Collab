# Hosting a Collab server URL

Collab no longer asks for or transmits a license key. The matching Node.js relay is now in the `CollabServer` folder. A URL points to that server after you deploy it on a machine or hosting service with a public address and TLS.

## Connect to a server

Open **Window > Collab**, enter a server URL, room code, and optional room password, then choose **Host room** or **Join room**. Use the WebSocket endpoint URL provided by your server operator, for example `wss://collab.example.com`. The client adds `/ws?room=...` automatically. Use `ws://` only on a trusted local network; public servers should use TLS (`wss://`).

## Run locally first

Install Node.js, open a terminal in `CollabServer`, and run:

```powershell
npm install
npm start
```

The local server listens on port 8787. On the same computer, set Server URL to `ws://localhost:8787`. For another computer on your LAN, use `ws://<server-computer-LAN-IP>:8787` and allow inbound TCP 8787 through the host firewall. This local setup is for testing; public use needs TLS.

## Get a public URL with Render

1. Put the `CollabServer` folder in a GitHub repository. The host needs to read these files to build the service; Unity Version Control is not needed for this.
2. Sign in to Render, choose **New > Blueprint**, and connect the GitHub repository. Select the `CollabServer` directory as the Blueprint root if prompted. Render reads `render.yaml` and builds the Docker image.
3. After the service deploys, copy its `onrender.com` hostname. In Unity, set the Server URL to `wss://<service-name>.onrender.com` (no `/ws` suffix; Collab adds `/ws?room=...`).
4. Host a room and have another client join with the same room code and password.

On a fresh guest join, the host's `Assets`, `Packages`, and `ProjectSettings` files are authoritative. Guest-only eligible files are removed, and replaced/removed files are backed up under `Library/CollabBackups`. The guest must already have a compatible Unity Editor installed; Unity itself and generated `Library` data are never transferred. Restart Unity after the pull so package and project setting changes can take effect.

The server keeps room state in memory, so restarting it clears rooms and disconnecting the host ends that room. Free hosting plans may sleep or have usage limits; check current WebSocket support and limits before choosing one. Keep room passwords private and only connect to servers you trust: scene and project file sync sends project data through the selected server.
