# Saved connections

The console can keep a list of named connections, so you can move between CamusDB servers without
typing their addresses again. Select **Connections** in the app bar to open the list.

| Action | Result |
| --- | --- |
| **Connect** | Opens the connection. If it has a user or uses a token, the console asks for the password or the token first |
| **New connection** | Adds a connection. **Save** only stores it. **Save and connect** also opens it |
| Edit (pencil) | Changes a saved connection. The current session does not change until you connect |
| Delete (bin) | Removes the connection from the list. The server and its data do not change |

**Configure** can also save: select **Save this connection** and give it a name.

A saved connection holds the name, the endpoint, the database, the protocol, the user name, the backup
endpoint, the timeout and the row limit. The app bar shows the name of the connection that you are on.

## Rules

- **No password and no token is saved.** The console asks for it each time you connect, and after a
  reload of the page. An endpoint with a password in it (`http://user:password@host`) is refused.
- **The list belongs to one browser.** It is in `localStorage`, like the open tabs. Another browser or
  another person does not see it. It holds up to 100 connections.
- **Each browser tab has its own connection.** A reload opens the same saved connection again, with its
  saved database. A new browser tab opens the server from the [configuration](configuration.md).
- **A connect ends the current session.** An open transaction rolls back, and the dialog warns you first.

## When you move to another server

The SQL text of each tab stays. These things change, so that nothing runs on the wrong server:

- The results of all tabs are cleared.
- A data tab becomes a plain query tab. Its row actions would change the new server by the primary keys
  of the old one.
- A script that is running stops. The console tells you how many statements did not run.

This also applies when you change the endpoint in **Configure**.

## Consoles with a restricted endpoint

- With `CamusDB__LockEndpoint=true`, or after a [vendor launch](vendor-launch.md) that sets the
  endpoint, the console has one server. **Connections** and **Save this connection** are then hidden.
- With `ConsoleLaunch__AllowedEndpoints`, the console refuses to save or open a connection to a host
  that is not on the [list](../SECURITY.md#the-host-allowlist).
- With `CamusDB__RequireAccessToken=true`, a connection can sign in with a token only.
