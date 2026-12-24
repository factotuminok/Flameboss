# Flame Boss Local Controller

A self-hosted replacement for the Flame Boss phone app, for the
[Flame Boss 400 WiFi Smoker Controller](https://www.flameboss.com/product/flame-boss-400-wifi-smoker-controller-kit-universal/).

It talks directly to the controller's built-in web page on your LAN (no Flame Boss cloud account or app needed) and gives you:

- **Web dashboard** (Blazor + MudBlazor): live pit, meat, set-point, and blower readings, time-series charts for the current cook, a **Set Temperature** button that opens a dialog accepting 150–400 °F and sends it to the controller, and a **Cook history** table of past cooks from MongoDB.
- **REST API**: read status, set the pit target temperature, start/stop a cook, health checks.
- **Home Assistant via MQTT**: publishes sensor state and auto-discovery config so the controller shows up as a device in Home Assistant.
- **MongoDB cook log**: every poll during a cook is stored with a per-cook ID and timestamp, so past cooks can be reviewed later.

## How it works

```mermaid
flowchart LR
    FB["Flame Boss 400<br/>(http://&lt;ip&gt;/ and /set)"]
    subgraph App["Flameboss (ASP.NET Core, .NET 10)"]
        Poll["FlameBossPollingService<br/>every POLLSECONDS"]
        Svc["FlameBossService<br/>HTML scrape / form POST"]
        Data["FlamebossData<br/>(in-memory cook history)"]
        API["REST API /api/*"]
        UI["Dashboard /"]
        Mqtt["MqttService"]
        Store["CookReadingStore<br/>(queued writes)"]
    end
    HA["Home Assistant"]
    Broker["MQTT broker"]
    Mongo[("MongoDB<br/>readings")]

    Poll --> Svc
    Svc -- "GET /, GET /set" --> FB
    Svc -- "POST /set (s=temp)" --> FB
    Svc --> Data
    Data --> API
    Data --> UI
    Poll --> Mqtt --> Broker --> HA
    Poll --> Store --> Mongo
```

The Flame Boss 400 serves a plain HTML page on its local IP:

| Device URL | Used for |
|---|---|
| `GET /` | Pit temperature, blower %, Meat 1 temperature (parsed from the HTML tables) |
| `GET /set` | Current set temperature (value of the `s` form field) |
| `POST /set` with form field `s=<temp>` | Change the set temperature |

Sample captures of both pages are in `Flameboss/output.html` and `Flameboss/set.html`.

### Cook sessions

Polling only happens while a cook is active. Start/stop a cook with the dashboard's **Toggle Cook** button or `GET /api/toggle-cook`.

- Starting a cook clears history, assigns a new cook ID (a GUID), takes an immediate reading, then polls every `POLLSECONDS`.
- Each poll's reading is appended to the in-memory history that feeds the charts, published to MQTT, and logged to MongoDB under the cook ID.
- Stopping a cook clears the history and the cook ID, and publishes `0` to every MQTT sensor (pit, meat 1, blower, set temp) so Home Assistant doesn't keep showing the last reading. This includes the automatic stop below.
- If the controller can't be read for `UNREACHABLETIMEOUTSECONDS` (default 180 s, i.e. 3 minutes) during a cook, the cook is stopped automatically and a warning is logged. Each read times out after 10 s, so the stop can come up to ~10 s after the limit. The clock starts when a cook starts, so a cook started while the controller is off still gets the full time.
- **Auto-start:** separately from the cook poll, every `AUTOSTARTCHECKSECONDS` (default 300 s, i.e. 5 minutes; `0` disables it) while no cook is running, the app reads the controller and starts a cook if the read succeeds (the controller is on). It's armed when the app starts and whenever a check finds the controller unreachable, and disarmed once a cook runs. So a cook resumes by itself after an app restart or when you power the controller on, but a cook you stop while the controller stays on (cool-down) stays stopped until the controller has been off.
- Cook state and the chart history live only in memory and are lost when the app restarts; the MongoDB log is kept.

## Configuration

Settings are read through ASP.NET Core configuration: environment variables, or `dotnet user-secrets` when running locally in Development. Nothing is hard-coded in the repo. Names are case-insensitive.

| Variable | Default | Notes |
|---|---|---|
| `FLAMEBOSSURL` | (required) | Controller base URL, e.g. `http://192.168.1.178/`. A trailing `/` is added if missing. |
| `MQTTBROKER` | `localhost` | MQTT broker host (port 1883). |
| `MQTTUSERNAME` | (none) | MQTT username. Treat as a secret. |
| `MQTTPASSWORD` | (none) | MQTT password. **Secret**: never put it in a committed file. |
| `DEVICENAME` | `flameboss` | Home Assistant device identifier. |
| `FRIENDLYNAME` | `Flame Boss` | Home Assistant device name and sensor name prefix. |
| `POLLSECONDS` | `5` | Poll interval, at least 1. |
| `UNREACHABLETIMEOUTSECONDS` | `180` | Stop the current cook after the controller has been unreachable this long, at least 1. |
| `AUTOSTARTCHECKSECONDS` | `300` | While no cook is running, how often to check whether the controller is on and auto-start a cook; `0` disables auto-start. |
| `MONGODBURI` | (none) | MongoDB connection string for the cook log, e.g. `mongodb://user:pass@host:27017/flameboss?authSource=flameboss`. **Secret** (contains the password). Unset: readings aren't logged (warned at startup). |
| `MONGODBDATABASE` | `flameboss` | Database for the cook log. |
| `TZ` | container default (UTC) | Time zone for the charts' time axis, e.g. `America/Chicago`, and the fallback for cook-history dates if the browser's zone is unknown. MongoDB timestamps are always UTC. |

The app exits at startup if `FLAMEBOSSURL` is missing, if `POLLSECONDS` is below 1, or if it can't connect to the MQTT broker.

## Running

### Locally

Requires the .NET 10 SDK. Store the settings as user secrets; they live in your user profile, outside the repo:

```sh
cd Flameboss
dotnet user-secrets set FLAMEBOSSURL http://192.168.1.178/
dotnet user-secrets set MQTTBROKER 192.168.1.3
dotnet user-secrets set MQTTUSERNAME mqtt
dotnet user-secrets set MQTTPASSWORD '<password>'
dotnet user-secrets set DEVICENAME flameboss_bbq
dotnet user-secrets set FRIENDLYNAME "Flame Boss BBQ"
dotnet run --launch-profile http
```

The dashboard is at <http://localhost:5163>. Exported environment variables override user secrets.

### Docker Compose

`compose.yaml` passes the variables through from your shell, or from a `.env` file next to it (git-ignored by `*.env`):

```sh
cat > .env <<'EOF'
FLAMEBOSSURL=http://192.168.1.178/
MQTTBROKER=192.168.1.3
MQTTUSERNAME=mqtt
MQTTPASSWORD=<password>
DEVICENAME=flameboss_bbq
FRIENDLYNAME=Flame Boss BBQ
POLLSECONDS=5
EOF
docker compose up --build
```

The dashboard is at <http://localhost:5163> (container port 8080).

### Kubernetes (k3s)

`.github/workflows/image.yaml` builds `ghcr.io/factotuminok/flameboss:{latest,sha-<commit>}` (linux/amd64) on every push to `main`.

The homelab k3s cluster deploys it with Argo CD from the private `factotuminok/homelab` repo (`apps/flameboss`), at `https://flameboss.lewisfamily4.com`:

- Settings (`FLAMEBOSSURL`, `MQTTBROKER`, `DEVICENAME`, `FRIENDLYNAME`, `POLLSECONDS`, `UNREACHABLETIMEOUTSECONDS`, `AUTOSTARTCHECKSECONDS`, `TZ`) come from the Kubernetes Secret `flameboss`, loaded with `envFrom`, so they can be changed without editing the manifests. `MONGODBDATABASE` is a plain `env` value in the Deployment.
- `MQTTUSERNAME` and `MQTTPASSWORD` come from the existing Kubernetes Secret `mosquitto` (keys `MQTT_USER`, `MQTT_PASSWORD`). `MONGODBURI` is built from Secret `flameboss-mongo` (keys `MONGO_USER`, `MONGO_PASS`), a Mongo user with `readWrite` on the `flameboss` database only. The manifests only reference these Secrets.
- The broker is the in-cluster `mosquitto` Service.
- Run one replica only: cook state is kept in memory.

To deploy a new build, set the image tag in `apps/flameboss/kustomization.yaml` in the homelab repo and Sync `flameboss` in Argo CD. `apps/flameboss/README.md` there has the details.

## REST API

| Method | Path | Description |
|---|---|---|
| `GET` | `/api/toggle-cook` | Starts a cook if none is active, otherwise stops it. Returns `Cook started` / `Cook stopped`. |
| `GET` | `/api/status` | Latest reading as JSON. Returns `400` if no cook is active. |
| `POST` | `/api/set-temperature?temperature=225` | Sets the pit target. Range is 100–400 °F. Returns `400` if no cook is active or the value is out of range, `503` if the controller can't be reached. |
| `GET` | `/api/alive` | Liveness check. Returns `200` if the poll loop has run in the last `POLLSECONDS × 5` seconds and, during a cook, the last successful device read is also within that window. Otherwise returns `400`. |
| `GET` | `/api/ready` | Always `200`. |
| `GET` | `/heartbeat` | Always `200 Alive`. |
| `GET` | `/api` | Banner text. |
| `GET` | `/openapi/v1.json` | OpenAPI document (Development environment only). |

Example `/api/status` response:

```json
{
  "pit": 225,
  "meat1": 160,
  "setTemperature": 225,
  "blowerPercentage": 35,
  "lastUpdate": "2026-11-08T14:05:00"
}
```

Values the controller shows as `---` (for example, an unplugged probe) are reported as `0`.

## Home Assistant (MQTT)

At startup the app publishes discovery config to `homeassistant/sensor/flameboss_<id>/config`. On every poll during a cook, it publishes state to `homeassistant/sensor/flameboss_<id>/state`. When a cook stops (manually or by the unreachable auto-stop), it publishes `0` to every state topic; a poll that was in flight when the cook stopped is not published.

| `<id>` | Sensor | Unit |
|---|---|---|
| `pit` | `<FRIENDLYNAME> Pit Temperature` | °F |
| `meat1` | `<FRIENDLYNAME> Meat 1 Probe` | °F |
| `blower` | `<FRIENDLYNAME> Blower` | % |
| `set_temp` | `<FRIENDLYNAME> Set Temp` | °F |

Discovery messages are retained, so Home Assistant rediscovers the sensors after its own or the broker's restart without restarting this app. The Blower sensor has no `device_class` (Home Assistant rejects an empty one).

## Cook log (MongoDB)

On every poll during a cook, one document is inserted into the `readings` collection:

```json
{
  "cookId": "8a13f449-b1f9-435c-9db2-9083ea4d1fd5",
  "timestamp": { "$date": "2026-11-08T22:00:45.686Z" },
  "pit": 187,
  "meat1": 178,
  "setTemperature": 225,
  "blowerPercentage": 100
}
```

- `cookId` is new for every cook; `timestamp` is the UTC time of the reading. The collection has an index on `{cookId, timestamp}` (created on the first write).
- Only successful reads are logged. A poll where the controller can't be reached, returns an error, or serves a page without the Pit, Meat 1, Blower rows or the set-temperature field is a failed attempt: nothing is written, and it counts toward the `UNREACHABLETIMEOUTSECONDS` auto-stop. A probe showing `---` is a successful read and is logged as `0`.
- Writes are queued in memory and written in the background, so a slow or unavailable MongoDB never delays polling, MQTT, or the dashboard. While MongoDB is down, the app retries every 5 s and writes the backlog in order once it's back. Readings still queued are lost if the app restarts during an outage; the queue keeps the newest 10,000.

The dashboard's **Cook history** table at the bottom of the page lists every cook in the log, newest first: cook date (first reading), total cook time (first to last reading), and highest pit and meat temperature (`—` if the probe read `---` throughout). The cook date uses the viewer's browser locale and time zone (`Intl.DateTimeFormat().resolvedOptions()`) in that culture's short date + short time format, e.g. `11/8/2026 4:26 PM` (en-US), `08/11/2026 22:26` (en-GB), `08.11.2026 23:26` (de-DE); until the browser answers, or if the server doesn't know its locale/zone, the server's culture and `TZ` are used. The running cook is marked **In progress**. The table reloads when the page opens, when a cook starts or stops, and every 60 s.

List cooks with their reading counts and time range:

```js
db.readings.aggregate([
  { $group: { _id: "$cookId", readings: { $sum: 1 }, start: { $min: "$timestamp" }, end: { $max: "$timestamp" } } },
  { $sort: { start: -1 } }
])
```

## Limitations

- Only **Meat 1** is read. The device page also shows Meat 2 and Meat 3, but they're ignored.
- Fahrenheit only.
- The dashboard's chart history is kept in memory only (the MongoDB cook log is persistent). No multi-instance support.
- Setting the temperature through the REST API requires an active cook (the dashboard button doesn't).
- Data comes from scraping the controller's HTML, so a firmware change to that page would break parsing.

## Project layout

```
Flameboss/
  Program.cs                  DI setup, settings binding/validation, endpoint mapping
  Configuration.cs            Settings record (bound from env vars / user secrets)
  FlameBossService.cs         Device scraping, set-temperature POST, start/stop/toggle cook
  FlameBossPollingService.cs  Background poll loop (active only during a cook)
  FlamebossData.cs            Static in-memory state and cook history
  CookReadingStore.cs         MongoDB cook log (queued background writes)
  FlameBossController.cs      REST API
  MqttService.cs              MQTT connection, HA discovery, state publishing
  Components/Pages/Home.razor Dashboard and charts
  Components/SetTemperatureDialog.razor  Set-temperature dialog (150–400 °F)
  output.html, set.html       Sample controller pages (parsing reference)
  Dockerfile
compose.yaml                  Local container run; settings from shell or .env
.github/workflows/image.yaml  Builds and pushes ghcr.io/factotuminok/flameboss
```
