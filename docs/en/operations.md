---
layout: default
title: Server deployment and settings
nav_url: operations.html
lead: "The server architecture, how to start each distribution, and the settings an administrator needs first."
prev_url: roles.html
prev_title: Roles and permissions
next_url: integration.html
next_title: Integrations
---

<!-- This used to be one page. Send old links to moved sections (such as operations.html#webhooks) to their new page -->
<script>
(function () {
  var moved = {"folder-link": "integration.html", "setting-it-up": "integration.html", "where-to-put-files": "integration.html", "checking-the-results": "integration.html", "api-keys": "integration.html", "issuing-a-key": "integration.html", "trying-it": "integration.html", "notes": "integration.html", "integration-api": "integration.html", "specification-openapi": "integration.html", "endpoints": "integration.html", "importing-csv": "integration.html", "sending-again-without-registering-twice-idempotency-key": "integration.html", "reading-production-results-from-where-you-left-off": "integration.html", "promises-that-keep-integrations-working-after-upgrades": "integration.html", "equipment-events": "integration.html", "preparation": "integration.html", "what-to-send": "integration.html", "what-happens-after-an-event-arrives": "integration.html", "trying-the-sample-docker": "integration.html", "webhooks": "integration.html", "registering-a-destination": "integration.html", "events-to-notify": "integration.html", "what-is-sent": "integration.html", "what-the-receiver-should-check": "integration.html", "when-delivery-fails": "integration.html", "trying-the-samples": "integration.html", "promises-that-keep-receivers-working-across-upgrades": "integration.html", "security": "security.html", "https": "security.html", "audit-log": "security.html", "operations-recorded": "security.html", "filtering": "security.html", "deletion-and-tampering": "security.html", "purging-old-records": "security.html", "database": "database.html", "differences-from-sqlite": "database.html", "when-it-does-not-start": "database.html", "backup": "database.html", "sqlite": "database.html", "postgresql--sql-server": "database.html", "keys-in-the-data-folder": "database.html"};
  var id = decodeURIComponent(location.hash.slice(1));
  if (moved[id]) location.replace(moved[id] + location.hash);
})();
</script>

Other information for administrators:

- [Integrations](integration.html)
- [Security and audit log](security.html)
- [Databases and backups](database.html)

## Architecture

The web client (Blazor WebAssembly) is served from the same origin by the API server (ASP.NET Core).
Nothing needs to be installed on users' devices.

| Component | Role |
|---|---|
| MesApp.Api | Business logic and database. Also serves the web client |
| MesApp.Client.Web | The client that runs in the browser |
| Database | One of SQLite (the default; a single file), PostgreSQL or SQL Server. Migrations are applied automatically at startup ([Using PostgreSQL / SQL Server](database.html#database)) |

## Distribution and startup

There are three ways to put it on a server. If you only want to try it on one PC, the [Microsoft Store desktop edition](https://apps.microsoft.com/detail/9p9fqjzh23hc?hl=en-US&gl=US) is the easiest
(other devices cannot connect to it, so use one of the methods below for shop-floor operation).

| Method | Best for | Get it from |
|---|---|---|
| ZIP (self-contained) | Putting it directly on a Windows / Linux server. No .NET installation needed | `ParallelFactoryMES-<version>-win-x64.zip` / `-linux-x64.zip` from [GitHub Releases](https://github.com/msmsrep/ParallelFactoryMES/releases/latest) |
| Docker | Running it in a container (amd64 / arm64) | `ghcr.io/msmsrep/parallelfactorymes` |
| Publish from source | Distributing your own modified version | `dotnet publish src/MesApp.Api -c Release -o publish` |

### Starting from the ZIP

In the extracted folder, double-click `start.cmd` on Windows, or run `sh start.sh` on Linux.
The default port is 5000. To change it, set the environment variable `MESAPP_URLS` (for example `http://0.0.0.0:8080`) before starting.

The data is in the data folder (see below), so it is not lost when the extracted folder is replaced with a new version (see [Updating](#update) for the steps).

### Starting with Docker  {#docker}

```bash
docker compose up -d
```

The repository's `compose.yaml` starts it with SQLite, and `compose.postgres.yaml` starts it with PostgreSQL
(write `POSTGRES_PASSWORD=...` in `.env` first, then run `docker compose -f compose.postgres.yaml up -d`).
Open `http://<server IP>:8080` in a browser.

- The database and signing key are kept in a volume (`/data` inside the container). They are not lost when the container is recreated
- The default time zone is `TZ=Asia/Tokyo`. The business date boundary is judged in this time zone
- The container does not handle HTTPS. Terminate it at a reverse proxy in front, and specify the network the proxy is on
  with `ReverseProxy__KnownNetworks__0` (for example `172.16.0.0/12`) ([Running with HTTPS](security.html#https))
- To move to a new version, see [Updating](#update)

### Publishing from source and starting

```bash
dotnet publish/MesApp.Api.dll --urls http://0.0.0.0:5000
```

The ASP.NET Core 10 Runtime is required. Other PCs on the same LAN can access it at `http://<server IP>:5000`.

<div class="warn">
<p>Windows Firewall must <strong>allow incoming connections</strong> on that port.
Without this, other PCs cannot connect.</p>
</div>

The database file (`mesapp.db`) and the JWT signing key (`jwt-signing.key`) are created automatically in
**the data folder (by default `%LOCALAPPDATA%\ParallelFactoryMES`, `~/.local/share/ParallelFactoryMES` on Linux and `/data` on Docker; it can be changed with the environment variable `MESAPP_DATA_DIR`)**.
If a setting contains an absolute path, that path is used.

## Updating  {#update}

New versions are published on [GitHub Releases](https://github.com/msmsrep/ParallelFactoryMES/releases). First check what has changed and whether that version needs any action from you.
For the server editions, updating the server is all you need to do; nothing has to be reinstalled on the devices. The system is unavailable during the update, so do it during a break in work.

### Before updating

1. **Take a backup.** Stop the server and save the whole data folder ([Databases and backups](database.html#backup)).
   If you use PostgreSQL / SQL Server, back up the database as well (on Docker with PostgreSQL, stop only the app with `docker compose -f compose.postgres.yaml stop mesapp`). Also save any database or keys kept outside the data folder.
2. **Note the settings you changed.** If you have edited `appsettings.json`, note the items you changed. Settings made with environment variables carry over if you start with the same variables.

<div class="warn">
<p><strong>Changes to <code>appsettings.json</code> are lost when the folder is replaced.</strong>
The database connection also returns to the default (SQLite), so your data may appear to be gone.
Do not overwrite the whole file with the old one; copy only the items you changed into the new file (a new version may have added items).</p>
</div>

### Applying the update

| Method | Steps |
|---|---|
| ZIP | Stop the server → extract the new ZIP into a different folder → copy over the settings you changed → start with `start.cmd` in the new folder (`sh start.sh` on Linux). Keep the old folder until you have checked the result |
| Docker | `docker compose pull` → `docker compose up -d`. With PostgreSQL, add `-f compose.postgres.yaml` to both. If you have pinned the image version, change it first |
| Publish from source | Stop the server → get the new version's source and publish it into a new folder → copy over the settings you changed → start |
| Microsoft Store edition | Close the app and update it from Library in Microsoft Store. Nothing is needed if automatic updates are on. It may be published later than on GitHub Releases |

The database structure is updated automatically at startup. You can skip intermediate versions when updating from an older one.

<div class="warn">
<p><strong>Do not uninstall the Microsoft Store edition in order to update it.</strong> The data is deleted along with it.
To back it up, close the app and copy the whole folder <code>%LOCALAPPDATA%\Packages\msmsrep.ParallelFactoryMES_77t1an0ygyrva\LocalState</code>.</p>
</div>

### After updating

- Check that it starts, that you can sign in, and that the data from before the update is shown
- On devices that still show the old screens, reload the browser (`Ctrl` + `F5`)
- If you use folder integration, the integration API or webhooks, check that each is working ([Integrations](integration.html))

### Returning to the previous version

Stop the server, restore the backup taken before the update, and start the previous version (for the ZIP, the old folder you kept; for Docker, pin the image to the previous version).
Data entered after the update is lost.

When restoring a SQLite backup, first move the current `mesapp.db*` (including `-wal` / `-shm`) elsewhere.
Mixing in files from the new version can corrupt the data.

<div class="warn">
<p><strong>Do not return only the app to the previous version.</strong>
If the update changed the database structure, the previous version will not work correctly.</p>
</div>

## Settings  {#settings}

Edit `appsettings.json` or override the values with environment variables.

| Setting | Environment variable | Default |
|---|---|---|
| DB connection string (the file location for SQLite) | `Database__ConnectionString` | `Data Source=mesapp.db` |
| DB provider | `Database__Provider` | `Sqlite` (`PostgreSql` / `SqlServer` are also possible) |
| Data folder (DB and signing key) | `MESAPP_DATA_DIR` | `%LOCALAPPDATA%\ParallelFactoryMES` (`~/.local/share/ParallelFactoryMES` on Linux, `/data` on Docker) |
| Business date boundary hour | `BusinessDay__BoundaryHour` | `6` (6:00 a.m.) |
| Code type printed on reports | `Printing__CodeType` | `Code128` (`QrCode` / `Both` / `Code39` are also possible. See [Barcodes and QR codes on reports](reports.html)) |
| Approve work orders automatically when all processes are completed | `Execution__AutoApproveWorkOrders` | `false` (a person approves. See [Approving automatically when all processes are completed](execution.html#auto-approval)) |
| Maximum number of photos per nonconformance | `NonconformancePhotos__MaxCount` | `5` (1 to 50) |
| Maximum size of one nonconformance photo (MB) | `NonconformancePhotos__MaxSizeMB` | `2` (1 to 20. Photos are stored in the database, so a higher limit makes the database larger) |
| Audit log retention period (years) | `Audit__RetentionYears` | `5` |
| Access token lifetime (minutes) | `Jwt__AccessTokenLifetimeMinutes` | `60` |
| Refresh token lifetime (hours) | `Jwt__RefreshTokenLifetimeHours` | `12` |
| JWT signing key file | `Jwt__SigningKeyFile` | `jwt-signing.key` (created automatically if it does not exist) |
| Automatic creation of the initial administrator | `MesAdmin__UserName` / `MesAdmin__Password` / `MesAdmin__DisplayName` | Not set |
| IPs of trusted reverse proxies | `ReverseProxy__KnownProxies__0` (`__1`, `__2` … for more) | Not set (forwarded headers are not read) |
| Networks of trusted reverse proxies | `ReverseProxy__KnownNetworks__0` (CIDR, for example `192.168.10.0/24`) | Not set |
| Folder integration: integration folder | `FolderLink__Root` | Not set (no integration) |
| Folder integration: importing user | `FolderLink__UserName` | Not set |
| Folder integration: scan interval (seconds) | `FolderLink__PollSeconds` | `30` |
| Folder integration: language of results | `FolderLink__Language` | `ja` (`en` is also allowed) |
| Equipment events: maximum events per request | `EquipmentEvents__MaxBatchSize` | `1000` |
| Equipment events: allowed lead of event time (seconds) | `EquipmentEvents__MaxFutureSkewSeconds` | `300` |
| Equipment events: time until reception is considered stopped (minutes) | `EquipmentEvents__SilenceMinutes` | `10` |

### Business date boundary hour

Changing `BusinessDay__BoundaryHour` changes the date boundary for totals and numbering.
For example, setting it to `8` makes 8:00 a.m. the point where the date changes.
Set it to match the start time of your shifts.

### Unattended setup

An example of creating the initial administrator without using the screens. **It applies only while there are no users**,
and the password must be changed at the first sign-in (until it is changed, no API other than password change can be used).

```powershell
$env:MesAdmin__UserName="admin"; $env:MesAdmin__Password="Passw0rd123"; dotnet publish/MesApp.Api.dll
```

If `MesAdmin__Password` is not specified, no initial administrator is created (so that no account is left
whose password nobody knows). In that case, create it on the [initial setup screen](getting-started.html).

## Limitations

| Item | Status |
|---|---|
| PostgreSQL / SQL Server | Supported ([Using PostgreSQL / SQL Server](database.html#database)). There is no function for moving existing SQLite data |
| Docker and ZIP distribution | Supported ([Distribution and startup](#distribution-and-startup)) |
| HTTPS | Not enforced by the app (terminate at a reverse proxy; [Running with HTTPS](security.html#https)) |
| Automatic data collection from equipment and scales | Not supported (entered by hand) |
| EDI / ASN integration | Not supported |
| Tracking by serial number (individual unit) | Not supported (by lot only) |
| Multi-step approval workflow | Not supported (single-step approval) |

## Testing

```bash
dotnet test ParallelFactoryMES.slnx
```

This runs the integration tests of the API.

## Publishing this guide

This guide is managed as Markdown in the `docs/` folder. The English version is in `docs/en/`, with the same file names as the Japanese version. To publish it on GitHub Pages,
set the following under the repository's **Settings → Pages**.

- Source: `Deploy from a branch`
- Branch: `master` (or `main`) / folder: `/docs`

To update the content, edit `docs/*.md` (and `docs/en/*.md`) and commit, and it is republished automatically.
When you add a page, also add an item to both `ja` and `en` in `docs/_data/nav.yml` so that it appears in the left menu.
