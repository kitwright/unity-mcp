# Security Policy

## Reporting a Vulnerability

**Please do not report security vulnerabilities through public GitHub issues.**

Use GitHub's private reporting on this repository (**Security → Report a vulnerability**), or email
**contact@kitwright.dev** with:

- A clear description of the issue
- Steps to reproduce, or a proof-of-concept
- The package version affected (`package.json` → `version`)
- Your OS, Unity Editor version, and MCP client
- Optional: a suggested fix

We aim to acknowledge reports within **3 business days** and to share an initial assessment within
**10 business days**. Fixes ship as patch releases.

## Guarantees We Make

These are the properties a report can hold us to:

- **Loopback only.** The HTTP transport binds `IPAddress.Loopback` and the keepalive broker listens on
  `127.0.0.1`. There is no LAN bind option, so anything reachable off-host is a bug.
- **One web page, and only when switched on.** The SpriteLens web link (the SpriteLens toggle, off by default)
  opens a second loopback port, the first free one of 47630 to 47634, that answers only requests whose
  `Origin` is exactly `https://spritelens.com` and only a browser the user has connected to this project.
  Turning the link on opens the page with a random code that works once, for ten minutes, and with the
  project's name to show there, both after the address's `#`, which a browser never sends to the site.
  Pressing Connect there sends the code back with a key the browser made for itself, and the Editor keeps
  only the key's SHA-256.
  A browser that is not connected is told nothing about the project, and turning the link off disconnects
  every browser. The link tells a connected page the project's name and folder name, the
  Unity version, the active scene's name and whether the Editor is playing, paused or compiling, and it
  saves a prefab with its PNG pictures under `Assets/SpriteLens`. It calls no MCP tool, runs no code and
  returns no file. The MCP port refuses every web page, that one included, whether the link is on or off.
- **Compile process.** `execute_code` compiles in a child process of the Editor, reached over a named pipe open to the
  current user only, never the network. It compiles and nothing else: checking, loading and running stay in the
  Editor. Each answer is signed with a key the Editor passed in the child's environment, so the Editor never loads
  what another process put on that pipe name.
- **Project containment.** File-touching tools route through `PathSafety`, which resolves the target and
  rejects anything outside the project root with `PATH_OUTSIDE_PROJECT`. By design, `import_asset` reads
  its source from any absolute path, a build writes to the output folder it is given, and the memory
  snapshot tools read absolute `.snap` paths.
- **Access token.** Every tool request must carry this project's access token, which is part of the client
  URL, on both transports. Treat that URL and the client config files holding it as secrets and keep them
  out of version control.
- **No credentials in logs.** Broker tokens, session ids, and client config secrets must not appear in
  the Unity console, the MCP Server window's interaction log, or a tool's error payload.

## What Counts as a Security Issue

- Reaching the server or the broker from another host
- Reading or writing files outside the Unity project root, including through symlinks, junctions, or
  `..` traversal that gets past `PathSafety`
- Executing code without a tool call that asked for it — for example a crafted MCP message that reaches
  `execute_code`'s compile step, or a resource read that evaluates its payload
- Bypassing the `Origin` check, or reaching a project whose pin a request does not carry — a web page
  posting through a browser, or a pinned URL answered by a sibling editor. A URL with no `/p/<pin>/` at
  all is served on purpose, for configs written before pinning; the sweep at server start rewrites those,
  so a pinless request being answered is a stale config, not a bypass
- A tool request served without the access token
- Through the SpriteLens web link: getting an answer from it with another `Origin`, learning anything about
  the project from a browser the user never connected, connecting with a used or expired code, writing outside
  `Assets/SpriteLens`, writing anything but a prefab, its PNG pictures and their `.meta` files, or getting
  code to run
- Credential or token leakage in logs, exported configs, or error responses

## What Doesn't Count

- Tools that intentionally modify the Unity project — `execute_code`, `write_file`, and
  `delete_asset` do exactly what they say, and any client that reaches the server can call them
- Issues that require the attacker to already run code as the user on the same machine. Such a process can
  read the access token from the client config files or EditorPrefs and then call every tool; the console
  log naming each new client is observability, not a gate. The same holds for the SpriteLens web link: a
  local process can send any `Origin` it likes
- Getting past `execute_code`'s `safety_checks`. The flag is a tool argument, so any client that can
  call `execute_code` can pass `safety_checks=false` and skip both the source blocklist and the
  compiled-assembly guard — no bypass is needed, and finding a pattern the blocklist misses is not a
  vulnerability. It catches accidents, never a caller that wants through. What does count is code
  running without a tool call that asked for it, above
- Vulnerabilities in Unity or in third-party packages — report those upstream first; we bump our pins
  once the upstream fix lands
