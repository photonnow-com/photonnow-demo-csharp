# Photon Now demo: a soda machine in C#

A console app that plays a soda machine and connects to [Photon Now](https://photonnow.com). It is the
sample for connecting your own software on a device: one source file, no Photon Now SDK, a WebSocket
and JSON.

It shows these things:

- stock and health on the dashboard, updated as they change
- actions an operator runs from the dashboard: Dispense, Restock, Simulate jam, Clear jam, and Lock and Unlock buying
- an alert when a product is running low
- reconnecting when the agent restarts
- a log file the dashboard's View logs follows, and an update archive Photon Now installs

It also serves a page for phones, so people can buy from the machine through a Photon Now web tunnel.

The code is in [`PhotonDemoApp/Program.cs`](PhotonDemoApp/Program.cs), and the page is
[`PhotonDemoApp/shop.html`](PhotonDemoApp/shop.html).

## Try it in Docker

You need a Photon Now account and Docker. In the dashboard, open **Devices**, choose **Add Device**, then
**Try the demo**. That adds a demo device and the `soda-machine` application with its actions, and
shows a command like this one:

```sh
docker run --pull=always -it --restart unless-stopped --name soda-machine \
  -e PHOTON_ENROLL_CODE=<code> \
  -e PHOTON_HOST=<host> \
  -e PHOTON_PORT=443 \
  -e PHOTON_SECURE=true \
  -e PHOTON_APPLICATION=soda-machine \
  photonnow/demo:latest
```

The container runs the Photon Now agent and this app side by side. The device comes online, and the
machine's state, stock and health appear on its row in **Devices**. The machine keeps running, and Docker
starts it again after a restart with the same device, until you remove it with
`docker rm -f soda-machine`. The enrollment code in the command works once, so a new container needs a
new command.

`Q` leaves the machine's screen and the machine carries on in the background. To see the screen again,
run `docker exec -it soda-machine soda`, or open a terminal on the device from the dashboard and type
`soda`. Its keys work there too.

## Run it next to an agent

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download) and a device with the Photon Now agent
installed: **Add Device** in the dashboard gives you its install command. Run the app on that device.

**Try the demo** creates the `soda-machine` application; you do not need to run its Docker command, and
you can delete the demo device it adds. Then assign the application to your device under
**Applications**.

```sh
PHOTON_APPLICATION=soda-machine dotnet run --project PhotonDemoApp
```

In PowerShell:

```powershell
$env:PHOTON_APPLICATION = "soda-machine"; dotnet run --project PhotonDemoApp
```

Without `PHOTON_APPLICATION` the machine runs on its own and reports nothing.

## Using it

From the keyboard:

| Key | What it does |
|---|---|
| `1` `2` `3` | Sell a Cola, an Orange or a Water |
| `R` | Restock, 20 of each |
| `J` | Jam the dispenser |
| `H` | Clear the jam |
| `Q` | Quit, or leave the screen in `soda` |

From the dashboard, open the device and choose **Run action**:

| Action | What it does |
|---|---|
| Dispense | Sells the product and quantity you pick. Fails with `slot_empty` when the product is sold out, `not_enough_stock` when you ask for more than is left, and `jammed` while the dispenser is jammed. |
| Restock | Fills every product back to 20. |
| Simulate jam | Jams the dispenser, as a stuck can would. |
| Clear jam | Clears a jammed dispenser. |
| Lock buying | Stops sales from the page for phones. The page still shows the stock and says buying opens soon. The keyboard and Dispense still sell. |
| Unlock buying | Lets phones buy from the page again. The machine starts with buying open. |

The actions, their fields and what each answers are defined in Photon Now, on the `soda-machine`
application under **Applications**. [`PhotonDemoApp/photon-actions.json`](PhotonDemoApp/photon-actions.json)
holds the same list: import it there from the ⋯ menu beside **Add action**. This program only answers them.

A sale that leaves fewer than 3 of a product raises an `inventory.low` alert. If Photon cannot
take it, for example while the device is offline, the app sends it again with its next report. A
jam reports the app as degraded until it is cleared.

## The screen in another terminal

The app also shows its screen on port 8001, on this computer only, for the `soda` command in the Docker
image. A viewer gets the screen each time it changes and its keys work as the keyboard's do. That matters
when Photon Now starts the app itself, since then no one sees the app's own screen.

## Updating it from the dashboard

[`PhotonDemoApp/photon-app.json`](PhotonDemoApp/photon-app.json) is the manifest Photon Now installs the
app with: where it goes, the command that starts it, that the agent starts it with the device and keeps it
running, the address that says it answers, and its log folder. Publish the app, put the manifest at the
root of a `.tar.gz`, upload it under **Files**, and run **Update app** on the device. Photon Now stops the
running copy, swaps the folder, starts the new version, and rolls back if it does not answer.

An installed copy reads its manifest: it connects as the application the manifest names, the page shows
its version, and it writes `soda-machine.log` in the manifest's `logs` folder, which **View logs** follows.
A copy started any other way has no manifest and does none of this.

To install it on every new device, make an action flow with an **Update App** step for the archive. Open
`soda-machine` under **Applications**, pick that flow as its **Enrollment flow** and turn on **Run this on
enrollment**, which an administrator confirms with a two-factor code. A device you then add with
`soda-machine` as its application runs the flow when it first connects and installs the app on its own. The
Docker image already has the app, so this is for your own devices.

## The page for phones

The app serves a page on port 8000: the three products, how many of each are left, and a Buy button
for each. It listens on this computer only. To open it from a phone, open the device in the dashboard,
go to **Tunnels**, choose **Add tunnel**, and pick **HTTP / HTTPS** with local port `8000`. Then open
the tunnel's address on the phone.

A purchase sells from the same stock as the keyboard and the dashboard, and every open page shows the
change about a second later. While buying is locked, the page shows the stock and sells nothing. If
another program already uses port 8000, the app runs without the page and says so on its screen.

The app also counts the pages open right now. Each page sends a random name with its stock requests,
and one that has not asked for 5 seconds is no longer counted. `/visitors` answers the count, as
`{"visitors":12}`, to any website, so a slide shown somewhere else can show how many people are looking.

## How it talks to Photon Now

The agent on the device listens on `127.0.0.1`, port 19140, while an application is assigned to that
device. The app connects there and sends one JSON object per message:

```
app:   {"type":"hello","protocol":1,"application":"soda-machine"}
agent: {"type":"ready","protocol":1,"application":"soda-machine",
        "actions":["clear-jam","dispense","lock-buying","restock","unlock-buying"],
        "limits":{"maxFrameBytes":65536,"maxReportBytes":8192,"maxReportBurst":6,
                  "reportRefillSeconds":10,"maxAlertsPerMinute":10}}

app:   {"type":"report",
        "state":{"machineState":"Idle","buying":"Open","inventory":{"Cola":12,"Orange":8,"Water":15},"totalItems":35},
        "health":{"status":"healthy"}}
agent: {"type":"ack"}

agent: {"type":"invoke","id":"7c8f4b1a","action":"dispense","input":{"sku":"Cola","quantity":10}}
app:   {"type":"report",
        "state":{"machineState":"Idle","buying":"Open","inventory":{"Cola":2,"Orange":8,"Water":15},"totalItems":25},
        "health":{"status":"healthy"}}
app:   {"type":"alert","id":"alert-1","severity":"warning","key":"inventory.low",
        "message":"Cola stock is below 3","dedupKey":"cola-low",
        "metadata":{"sku":"Cola","remaining":2}}
app:   {"type":"result","id":"7c8f4b1a","result":{"dispensed":true,"remaining":2}}
agent: {"type":"ack"}
agent: {"type":"ack","id":"alert-1","alertId":"c3a9e1d4-27b6-4f0e-9a85-1e4b6d2f7c93",
        "deduplicated":false,"occurrenceCount":1}
```

The agent handles the device's identity and the connection to Photon Now, so the app needs no
credentials of its own.
The full protocol is in the [Photon Now docs](https://photonnow.com/docs/integrating), which you can
read once you have an account.

## Questions and changes

Open an issue for a question or a bug. We do not take pull requests on this repository.
To report a security problem, see [SECURITY.md](SECURITY.md).

## License

[MIT-0](LICENSE). Copy what you need into your own app; no attribution is required.
