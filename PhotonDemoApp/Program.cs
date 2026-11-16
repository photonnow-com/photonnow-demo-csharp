using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// A soda machine connected to Photon Now.
//
// The Photon Now agent on this device listens on 127.0.0.1. The machine connects to it and says
// which application it is. From then on it reports its stock and health, answers the actions an
// operator runs from the dashboard, raises an alert when a product runs low, and reconnects when
// the agent restarts.
//
// PHOTON_APPLICATION is the application's name in Photon Now. Without it, the name in the
// photon-app.json beside the app, which Photon Now installs an update with. Without either the
// machine runs on its own.
// PHOTON_APP_CHANNEL_PORT is the agent's port, for an agent that does not listen on 19140.
//
// Program reads the keyboard and draws the screen. SodaMachine keeps the stock. PhotonConnection
// is the part to copy into your own app: it is everything that talks to the agent. ShopPage serves
// the machine's page for phones on port 8000, for a Photon Now web tunnel. Installed reads the
// photon-app.json, LogFile keeps a log View logs can follow, and ScreenShare shows the screen to
// the soda command.

namespace PhotonDemoApp
{
    class Program
    {
        private static readonly SodaMachine _machine = new SodaMachine();
        private static readonly List<string> _lines = new List<string>();
        private static readonly object _screen = new object();
        private static readonly Installed _installed = Installed.Read();
        private static readonly ScreenShare _share = new ScreenShare(Press);
        private static LogFile? _log;
        private static PhotonConnection? _photon;
        private static string _page = "";

        static void Main()
        {
            _machine.Changed += Show;

            if (_installed.LogFolder != null)
            {
                LogFile log = new LogFile(_installed.LogFolder);
                _log = log;
                // Q, Ctrl+C and the signal that stops a service all end the process here.
                AppDomain.CurrentDomain.ProcessExit += (sender, e) => log.Write("The soda machine stopped.");
            }

            if (_installed.Version == null)
            {
                Show("The soda machine started.");
            }
            else
            {
                Show("The soda machine started, version " + _installed.Version + ".");
            }

            string? application = Environment.GetEnvironmentVariable("PHOTON_APPLICATION");

            if (string.IsNullOrWhiteSpace(application))
            {
                application = _installed.Application;
            }

            if (string.IsNullOrWhiteSpace(application))
            {
                Show("Running on its own. Set PHOTON_APPLICATION to connect to Photon.");
            }
            else
            {
                int port;
                if (!int.TryParse(Environment.GetEnvironmentVariable("PHOTON_APP_CHANNEL_PORT"), out port))
                {
                    port = 19140;
                }

                _photon = new PhotonConnection(application.Trim(), port, _machine);
                _photon.Message += Show;
                _photon.StatusChanged += Draw;
            }

            string? problem = new ShopPage(_machine, _photon).Start();
            if (problem == null)
            {
                _page = "localhost:" + ShopPage.Port;
            }
            else
            {
                _page = "off";
                Show("The shop page did not start: " + problem);
            }

            if (_photon != null)
            {
                _photon.Start();
            }

            problem = _share.Start();
            if (problem != null)
            {
                Show("The soda command cannot show this screen: " + problem);
            }

            Draw();

            while (true)
            {
                char key = char.ToUpperInvariant(ReadKey());

                if (key == 'Q')
                {
                    return;
                }

                Press(key);
            }
        }

        // A key from the keyboard or from the soda command. Q is not one of them: on the keyboard it
        // quits, and the soda command leaves on it without sending it.
        private static void Press(char key)
        {
            try
            {
                switch (char.ToUpperInvariant(key))
                {
                    case '1': _machine.Dispense("Cola", 1); break;
                    case '2': _machine.Dispense("Orange", 1); break;
                    case '3': _machine.Dispense("Water", 1); break;
                    case 'R': _machine.Restock(); break;
                    case 'J': _machine.Jam(); break;
                    case 'H': _machine.ClearJam(); break;
                }
            }
            catch (MachineException refused)
            {
                Show(refused.Message + ".");
            }
        }

        // A key from the terminal. Without a terminal, as when a service starts the app, keys are
        // read from standard input, and once that ends the machine runs from the dashboard alone.
        private static char ReadKey()
        {
            if (!Console.IsInputRedirected)
            {
                return Console.ReadKey(true).KeyChar;
            }

            int key = Console.In.Read();
            if (key < 0)
            {
                Thread.Sleep(Timeout.Infinite);
            }

            return (char)key;
        }

        // Adds a line to "What is happening", writes it to the log, and draws the screen again.
        // Without a terminal no one sees the screen there, so the line is printed too.
        private static void Show(string line)
        {
            string? problem = null;
            if (_log != null)
            {
                problem = _log.Write(line);
            }

            lock (_screen)
            {
                Remember(line);
                if (problem != null)
                {
                    Remember(problem);
                }
            }

            if (Console.IsOutputRedirected)
            {
                Console.WriteLine(line);
            }

            Draw();
        }

        private static void Remember(string line)
        {
            _lines.Add(DateTime.Now.ToString("HH:mm:ss") + "  " + line);
            if (_lines.Count > 7)
            {
                _lines.RemoveAt(0);
            }
        }

        // Draws the screen on the terminal, if there is one, and for the soda command.
        private static void Draw()
        {
            lock (_screen)
            {
                string screen = Screen();
                _share.Show(screen);

                if (!Console.IsOutputRedirected)
                {
                    Console.Clear();
                    Console.Write(screen);
                }
            }
        }

        private static string Screen()
        {
            string state = "Idle";
            string health = "Healthy";
            if (_machine.Jammed)
            {
                state = "Jammed";
                health = "Degraded";
            }

            List<string> stock = new List<string>();
            foreach (KeyValuePair<string, int> product in _machine.Stock())
            {
                stock.Add(product.Key + " " + product.Value);
            }

            string photon = "off";
            if (_photon != null)
            {
                photon = _photon.Status;
            }

            string page = _page;
            if (_machine.BuyingLocked)
            {
                page += ", buying locked";
            }

            StringBuilder screen = new StringBuilder();
            screen.AppendLine("PHOTON NOW  /  SODA MACHINE DEMO");
            screen.AppendLine(new string('=', 48));
            screen.AppendLine("State:  " + state.PadRight(12) + " Health: " + health);
            screen.AppendLine("Stock:  " + string.Join("  ", stock));
            screen.AppendLine("Photon: " + photon);
            screen.AppendLine("Page:   " + page);
            if (_installed.Version != null)
            {
                screen.AppendLine("Version: " + _installed.Version);
            }

            screen.AppendLine();
            screen.AppendLine("Keys: [1] Cola  [2] Orange  [3] Water  [R] Restock");
            screen.AppendLine("      [J] Jam   [H] Clear jam          [Q] Quit");
            screen.AppendLine();
            screen.AppendLine("What is happening");
            foreach (string line in _lines)
            {
                screen.AppendLine("  " + line);
            }

            if (_photon != null)
            {
                screen.AppendLine();
                screen.AppendLine("Dispense, Restock, Clear jam, Simulate jam, Lock buying");
                screen.AppendLine("and Unlock buying also run from the dashboard.");
            }

            return screen.ToString();
        }

        // The version for the page for phones, or null when the app was not installed by Photon Now.
        public static string? Version
        {
            get { return _installed.Version; }
        }
    }

    // Three products and a dispenser that can jam. The keyboard and the dashboard both use the
    // machine, each from its own thread, so it locks around its stock.
    class SodaMachine
    {
        public const int Full = 20;
        public const int Low = 3;

        private readonly object _gate = new object();
        private readonly Dictionary<string, int> _stock = new Dictionary<string, int>();
        private readonly List<string> _lowStock = new List<string>();
        private bool _jammed;
        private bool _buyingLocked;
        private int _restocks;

        public SodaMachine()
        {
            _stock["Cola"] = 12;
            _stock["Orange"] = 8;
            _stock["Water"] = 15;
        }

        // Raised each time the machine carries out an action, with a line that says what happened.
        public event Action<string>? Changed;

        public bool Jammed
        {
            get { lock (_gate) { return _jammed; } }
        }

        // Whether the operator has stopped phones buying from the page. The machine starts with
        // buying open.
        public bool BuyingLocked
        {
            get { lock (_gate) { return _buyingLocked; } }
        }

        // How many times the machine has been restocked since it started.
        public int Restocks
        {
            get { lock (_gate) { return _restocks; } }
        }

        // A copy of the stock: each product and how many are left.
        public Dictionary<string, int> Stock()
        {
            lock (_gate)
            {
                return new Dictionary<string, int>(_stock);
            }
        }

        // Sells a product and returns how many are left.
        public int Dispense(string sku, int quantity)
        {
            return Dispense(sku, quantity, false);
        }

        // Sells one can to a phone. While buying is locked, the page still shows the stock but
        // sells nothing. The keyboard and the dashboard dispense either way.
        public int Sell(string sku)
        {
            return Dispense(sku, 1, true);
        }

        private int Dispense(string sku, int quantity, bool toPhone)
        {
            int left;
            bool low = false;

            lock (_gate)
            {
                if (toPhone && _buyingLocked)
                {
                    throw new MachineException("buying_locked", "Buying opens soon");
                }

                if (!_stock.ContainsKey(sku))
                {
                    throw new MachineException("unknown_sku", "This machine does not sell '" + sku + "'");
                }

                if (quantity < 1)
                {
                    throw new MachineException("invalid_quantity", "The quantity must be a whole number, 1 or more");
                }

                if (_jammed)
                {
                    throw new MachineException("jammed", "The dispenser is jammed");
                }

                left = _stock[sku];

                if (left == 0)
                {
                    throw new MachineException("slot_empty", sku + " is out of stock");
                }

                if (left < quantity)
                {
                    throw new MachineException("not_enough_stock", "Only " + left + " " + sku + " left");
                }

                left -= quantity;
                _stock[sku] = left;

                if (left < Low && !_lowStock.Contains(sku))
                {
                    _lowStock.Add(sku);
                    low = true;
                }
            }

            string line;
            if (toPhone)
            {
                line = "Sold 1 " + sku + " to a phone, " + left + " left.";
            }
            else
            {
                line = "Dispensed " + quantity + " " + sku + ", " + left + " left.";
            }

            if (low)
            {
                line += " " + sku + " is running low.";
            }

            Changed?.Invoke(line);
            return left;
        }

        public void LockBuying(bool locked)
        {
            lock (_gate)
            {
                _buyingLocked = locked;
            }

            if (locked)
            {
                Changed?.Invoke("Buying locked. Phones see the stock and cannot buy.");
            }
            else
            {
                Changed?.Invoke("Buying unlocked.");
            }
        }

        public void Restock()
        {
            lock (_gate)
            {
                foreach (string sku in new List<string>(_stock.Keys))
                {
                    _stock[sku] = Full;
                }

                _lowStock.Clear();
                _restocks++;
            }

            Changed?.Invoke("Restocked, " + Full + " of each.");
        }

        public void Jam()
        {
            lock (_gate)
            {
                _jammed = true;
            }

            Changed?.Invoke("The dispenser jammed.");
        }

        // Returns whether there was a jam to clear.
        public bool ClearJam()
        {
            bool cleared;

            lock (_gate)
            {
                cleared = _jammed;
                _jammed = false;
            }

            if (cleared)
            {
                Changed?.Invoke("Jam cleared.");
            }
            else
            {
                Changed?.Invoke("No jam to clear.");
            }

            return cleared;
        }

        // The next product that needs a low-stock alert, and how many of it are left. Returns
        // false when there is none. A product stays on the list until AlertSent is called for it,
        // and restocking empties the list.
        public bool NextLowStock(out string sku, out int remaining)
        {
            lock (_gate)
            {
                if (_lowStock.Count == 0)
                {
                    sku = "";
                    remaining = 0;
                    return false;
                }

                sku = _lowStock[0];
                remaining = _stock[sku];
                return true;
            }
        }

        public void AlertSent(string sku)
        {
            lock (_gate)
            {
                _lowStock.Remove(sku);
            }
        }

        // Puts a product back on the list when its alert did not get through, if it is still low.
        public void AlertNotSent(string sku)
        {
            lock (_gate)
            {
                if (_stock[sku] < Low && !_lowStock.Contains(sku))
                {
                    _lowStock.Add(sku);
                }
            }
        }
    }

    // Thrown when the machine refuses an action. The code and message go back to the operator.
    class MachineException : Exception
    {
        public MachineException(string code, string message) : base(message)
        {
            Code = code;
        }

        public string Code { get; }
    }

    // The connection to the Photon Now agent on this device. Nothing else in the app talks to Photon.
    class PhotonConnection
    {
        private readonly string _application;
        private readonly int _port;
        private readonly SodaMachine _machine;

        // A WebSocket sends one message at a time, and a key press and an action from the dashboard
        // can both make the machine send at the same moment. Whoever holds this is the one sending.
        private readonly SemaphoreSlim _sending = new SemaphoreSlim(1, 1);

        // Alerts sent and not answered yet: each alert's id and its product.
        private readonly Dictionary<string, string> _alertsWaiting = new Dictionary<string, string>();

        private readonly Timer _resend;
        private ClientWebSocket? _socket;
        private bool _resendWaiting;
        private bool _held;
        private bool _poolEmpty;
        private bool _offline;
        private int _alertsSent;

        public PhotonConnection(string application, int port, SodaMachine machine)
        {
            _application = application;
            _port = port;
            _machine = machine;
            _resend = new Timer(OnResend);

            _machine.Changed += OnMachineChanged;
        }

        // "connecting", "connected", or "not connected" and why.
        public string Status { get; private set; } = "connecting";

        // Both are raised on a background thread.
        public event Action? StatusChanged;
        public event Action<string>? Message;

        // Returns at once. It connects in the background, and reconnects when the connection is lost.
        public void Start()
        {
            Task.Run(StayConnectedAsync);
        }

        // The agent listens only while an application is assigned to this device, and it is away for
        // a few seconds when it restarts or updates itself. A refused or dropped connection is
        // normal, so wait a little longer each time and try again.
        private async Task StayConnectedAsync()
        {
            int wait = 1;

            while (true)
            {
                ClientWebSocket socket = new ClientWebSocket();
                string why;

                try
                {
                    await socket.ConnectAsync(new Uri("ws://127.0.0.1:" + _port + "/"), CancellationToken.None);

                    await SendAsync(socket, new JsonObject
                    {
                        ["type"] = "hello",
                        ["protocol"] = 1,
                        ["application"] = _application
                    });

                    JsonObject? answer = await ReceiveAsync(socket);

                    if (answer != null && (string?)answer["type"] == "ready")
                    {
                        wait = 1;
                        _socket = socket;
                        SetOnline();
                        await SendStateAsync();

                        why = await ListenAsync(socket);
                    }
                    else if (answer != null)
                    {
                        // An error frame. Its message says why, for example that the application
                        // is not assigned to this device.
                        why = (string?)answer["message"] ?? "the agent did not accept the connection";
                    }
                    else
                    {
                        why = "the agent did not accept the connection";
                    }
                }
                catch (Exception error)
                {
                    why = Reason(error);
                }

                // Close the socket first, which ends any send still under way, and then wait for that
                // send to finish, so every alert written on this connection is in the list below.
                socket.Dispose();
                await _sending.WaitAsync();

                try
                {
                    _socket = null;

                    // An alert that got no answer may not have reached Photon, so it goes again on
                    // the next connection. Its dedupKey makes Photon count a copy with the first one.
                    lock (_alertsWaiting)
                    {
                        foreach (string sku in _alertsWaiting.Values)
                        {
                            _machine.AlertNotSent(sku);
                        }

                        _alertsWaiting.Clear();
                    }
                }
                finally
                {
                    _sending.Release();
                }

                SetOffline(why);

                await Task.Delay(TimeSpan.FromSeconds(wait));
                wait = Math.Min(wait * 2, 5);
            }
        }

        // Reads what the agent sends until the connection ends. Returns why it ended.
        private async Task<string> ListenAsync(ClientWebSocket socket)
        {
            string? closing = null;

            while (true)
            {
                JsonObject? frame = await ReceiveAsync(socket);

                if (frame == null)
                {
                    return closing ?? "the agent closed the connection";
                }

                switch ((string?)frame["type"])
                {
                    case "invoke":
                        await SendAsync(socket, Answer(frame));
                        break;

                    case "ack":
                        // The answer to an alert carries the alert's id. A report's ack has none.
                        AlertAnswered((string?)frame["id"]);

                        if (frame["id"] != null && (bool?)frame["deduplicated"] == true)
                        {
                            Say("Photon counted the low-stock alert with the earlier ones ("
                                + frame["occurrenceCount"] + " so far).");
                        }
                        else if (frame["id"] != null)
                        {
                            Say("Photon accepted the low-stock alert.");
                        }

                        break;

                    case "error":
                        string? code = (string?)frame["code"];
                        string? product = AlertAnswered((string?)frame["id"]);
                        JsonValue? retryAfter = frame["retryAfterMs"] as JsonValue;
                        int milliseconds;

                        if (product != null)
                        {
                            // Photon was busy or out of reach, so the alert goes again with the next
                            // report. Any other refusal would only be refused again.
                            if (code == "rate_limited" || code == "upstream_unavailable")
                            {
                                _machine.AlertNotSent(product);
                            }

                            Say("Photon did not take the low-stock alert: " + frame["message"]);
                        }
                        else if (code == "closed")
                        {
                            // The agent says why just before it closes the connection.
                            closing = (string?)frame["message"];
                        }
                        else if (code == "rate_limited" && frame["id"] == null
                                 && retryAfter != null && retryAfter.TryGetValue(out milliseconds))
                        {
                            SendAgainLater(milliseconds);
                        }
                        else
                        {
                            if (code == "ingest_paused")
                            {
                                // The data pool is empty, and this report was not kept.
                                _poolEmpty = true;
                                _held = false;
                            }

                            Say("Photon said no: " + frame["message"]);
                        }

                        break;

                    case "refused":
                        Say("Photon refused a report: " + frame["reason"]);
                        break;

                    case "status":
                        string? ingest = (string?)frame["ingest"];

                        // Reports stop in two ways. A pause that carries retryAfterMs is a short
                        // hold, and the agent sends the last report itself when it ends. Any
                        // other pause means the data pool is empty and no report is kept, so
                        // send the state as it is now when reports are taken again.
                        if (ingest == "active")
                        {
                            Say("Photon is taking reports again.");

                            if (!_held)
                            {
                                await SendStateAsync();
                            }

                            _held = false;
                            _poolEmpty = false;
                        }
                        else
                        {
                            Say("Photon paused reports: " + frame["reason"]);

                            if (frame["retryAfterMs"] == null)
                            {
                                _poolEmpty = true;
                                _held = false;
                            }
                            else if (!_poolEmpty)
                            {
                                _held = true;
                            }
                        }

                        break;
                }
            }
        }

        // Carries out an action run from the dashboard and answers it with a result frame, or with
        // an error frame when the machine cannot do it. Both carry the id of the invoke they answer.
        private JsonObject Answer(JsonObject invoke)
        {
            string? id = (string?)invoke["id"];
            string? action = (string?)invoke["action"];
            JsonObject input = invoke["input"] as JsonObject ?? new JsonObject();
            JsonObject result = new JsonObject();

            Say("The dashboard ran " + action + ".");

            try
            {
                switch (action)
                {
                    case "dispense":
                        result["dispensed"] = true;
                        result["remaining"] = _machine.Dispense(Sku(input["sku"]), Quantity(input["quantity"]));
                        break;

                    case "restock":
                        _machine.Restock();
                        result["restocked"] = true;
                        break;

                    case "clear-jam":
                        result["cleared"] = _machine.ClearJam();
                        break;

                    case "simulate-jam":
                        _machine.Jam();
                        result["jammed"] = true;
                        break;

                    case "lock-buying":
                        _machine.LockBuying(true);
                        result["locked"] = true;
                        break;

                    case "unlock-buying":
                        _machine.LockBuying(false);
                        result["locked"] = false;
                        break;

                    default:
                        throw new MachineException("unknown_action", "This machine has no action '" + action + "'");
                }
            }
            catch (MachineException refused)
            {
                Say(refused.Message + ".");

                return new JsonObject
                {
                    ["type"] = "error",
                    ["id"] = id,
                    ["code"] = refused.Code,
                    ["message"] = refused.Message
                };
            }

            return new JsonObject
            {
                ["type"] = "result",
                ["id"] = id,
                ["result"] = result
            };
        }

        private static string Sku(JsonNode? value)
        {
            if (value == null)
            {
                return "";
            }

            return value.ToString();
        }

        // The dashboard sends the quantity as a JSON number, which may not be a whole one. That
        // gives 0 here, which the machine refuses. An action run without a quantity sells one.
        private static int Quantity(JsonNode? value)
        {
            if (value == null)
            {
                return 1;
            }

            JsonValue? number = value as JsonValue;
            int quantity;

            if (number != null && number.TryGetValue(out quantity))
            {
                return quantity;
            }

            return 0;
        }

        private async void OnMachineChanged(string what)
        {
            await SendStateAsync();
        }

        // Sends the stock and health, and then the alert for each product a sale has left low.
        // With no connection it sends nothing: the next connection starts by calling this, and the
        // machine keeps a low product on its list until the alert has gone out. An alert that does
        // not get through puts its product back on the list.
        private async Task SendStateAsync()
        {
            await _sending.WaitAsync();

            try
            {
                ClientWebSocket? socket = _socket;

                if (socket == null)
                {
                    return;
                }

                // Read the machine only now that it is our turn to send, so two changes close
                // together are reported in the order they happened.
                await WriteAsync(socket, Report());

                string sku;
                int remaining;

                while (_machine.NextLowStock(out sku, out remaining))
                {
                    _alertsSent++;
                    string id = "alert-" + _alertsSent;

                    lock (_alertsWaiting)
                    {
                        _alertsWaiting[id] = sku;
                    }

                    _machine.AlertSent(sku);
                    await WriteAsync(socket, Alert(id, sku, remaining));
                }
            }
            catch (Exception)
            {
                // The connection dropped. ListenAsync sees that too, and the loop reconnects.
            }
            finally
            {
                _sending.Release();
            }
        }

        // Stock and health, as the dashboard shows them. The state can be any JSON object. The
        // health status is healthy, degraded or down.
        private JsonObject Report()
        {
            JsonObject inventory = new JsonObject();
            int total = 0;

            foreach (KeyValuePair<string, int> product in _machine.Stock())
            {
                inventory[product.Key] = product.Value;
                total += product.Value;
            }

            JsonObject state = new JsonObject();
            JsonObject health = new JsonObject();

            if (_machine.Jammed)
            {
                state["machineState"] = "Jammed";
                health["status"] = "degraded";
                health["reason"] = "Dispenser jammed";
            }
            else
            {
                state["machineState"] = "Idle";
                health["status"] = "healthy";
            }

            if (_machine.BuyingLocked)
            {
                state["buying"] = "Locked";
            }
            else
            {
                state["buying"] = "Open";
            }

            state["inventory"] = inventory;
            state["totalItems"] = total;

            return new JsonObject
            {
                ["type"] = "report",
                ["state"] = state,
                ["health"] = health
            };
        }

        // Photon counts alerts with the same dedupKey in the same five-minute window as one, so a
        // product that keeps selling does not send an email per can.
        private static JsonObject Alert(string id, string sku, int remaining)
        {
            return new JsonObject
            {
                ["type"] = "alert",
                ["id"] = id,
                ["severity"] = "warning",
                ["key"] = "inventory.low",
                ["message"] = sku + " stock is below " + SodaMachine.Low,
                ["dedupKey"] = sku.ToLowerInvariant() + "-low",
                ["metadata"] = new JsonObject
                {
                    ["sku"] = sku,
                    ["remaining"] = remaining
                }
            };
        }

        // Too many reports in a row. The agent says when the next one may go, and the dashboard
        // shows the last report that got through until then, so send the state again at that time.
        // Only one resend is ever waiting: a later call moves it.
        private void SendAgainLater(int milliseconds)
        {
            if (!_resendWaiting)
            {
                double seconds = Math.Ceiling(milliseconds / 1000.0);

                _resendWaiting = true;
                Say("Photon is holding reports. Sending the stock again in " + seconds + " s.");
            }

            _resend.Change(milliseconds, Timeout.Infinite);
        }

        private async void OnResend(object? state)
        {
            _resendWaiting = false;
            await SendStateAsync();
        }

        // Forgets an alert once it is answered, and returns its product. Null for any other answer.
        private string? AlertAnswered(string? id)
        {
            if (id == null)
            {
                return null;
            }

            lock (_alertsWaiting)
            {
                string? sku;
                if (_alertsWaiting.TryGetValue(id, out sku))
                {
                    _alertsWaiting.Remove(id);
                }

                return sku;
            }
        }

        private async Task SendAsync(ClientWebSocket socket, JsonObject frame)
        {
            await _sending.WaitAsync();

            try
            {
                await WriteAsync(socket, frame);
            }
            finally
            {
                _sending.Release();
            }
        }

        private static Task WriteAsync(ClientWebSocket socket, JsonObject frame)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(frame.ToJsonString());

            return socket.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
        }

        // One message from the agent. Null once the agent has closed the connection, or when what
        // it sent is not a JSON object, which ends the connection the same way.
        private static async Task<JsonObject?> ReceiveAsync(ClientWebSocket socket)
        {
            byte[] buffer = new byte[16 * 1024];
            MemoryStream message = new MemoryStream();

            while (true)
            {
                WebSocketReceiveResult received = await socket.ReceiveAsync(buffer, CancellationToken.None);

                if (received.MessageType == WebSocketMessageType.Close)
                {
                    return null;
                }

                message.Write(buffer, 0, received.Count);

                if (received.EndOfMessage)
                {
                    break;
                }
            }

            try
            {
                return JsonNode.Parse(message.ToArray()) as JsonObject;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private void SetOnline()
        {
            _offline = false;
            _held = false;
            _poolEmpty = false;
            Status = "connected";
            StatusChanged?.Invoke();
            Say("Connected to Photon as " + _application + ".");
        }

        // Shows the reason once per outage. The tries that follow only change the status line.
        private void SetOffline(string why)
        {
            why = why.TrimEnd('.');
            bool first = !_offline;

            _offline = true;
            Status = "not connected (" + why + ")";
            StatusChanged?.Invoke();

            if (first)
            {
                Say("Not connected to Photon: " + why + ". Trying again.");
            }
        }

        private void Say(string line)
        {
            Message?.Invoke(line);
        }

        private static string Reason(Exception error)
        {
            WebSocketException? dropped = error as WebSocketException;

            if (dropped != null && dropped.WebSocketErrorCode == WebSocketError.ConnectionClosedPrematurely)
            {
                return "the agent went away";
            }

            return error.GetBaseException().Message;
        }
    }

    // The machine's page for phones. It listens on this computer only. Open a web tunnel to port
    // 8000 from the dashboard, and anyone with the tunnel's address can buy from the machine.
    class ShopPage
    {
        public const int Port = 8000;

        // An open page asks for the stock once a second, so one that has not asked for this long
        // has been closed.
        private static readonly TimeSpan StillOpen = TimeSpan.FromSeconds(5);

        // Enough for any room. Past it a new page is not counted, so made-up names cannot fill
        // the machine's memory.
        private const int MostPages = 1000;

        private readonly SodaMachine _machine;
        private readonly PhotonConnection? _photon;

        // Each open page and when it last asked for the stock.
        private readonly Dictionary<string, DateTime> _pages = new Dictionary<string, DateTime>();
        private byte[] _html = new byte[0];

        // photon is null when the machine runs on its own.
        public ShopPage(SodaMachine machine, PhotonConnection? photon)
        {
            _machine = machine;
            _photon = photon;
        }

        // Returns null once the page is up, or why it could not start, such as another program
        // already using the port.
        public string? Start()
        {
            if (InUse())
            {
                return "another program is using port " + Port;
            }

            try
            {
                _html = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "shop.html"));

                WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
                builder.Logging.ClearProviders();
                builder.WebHost.UseUrls("http://localhost:" + Port);
                // A purchase has no body, so a large one is refused before it is read.
                builder.WebHost.ConfigureKestrel(LimitBody);

                WebApplication app = builder.Build();
                app.MapGet("/", Page);
                app.MapGet("/stock", Stock);
                app.MapGet("/visitors", Visitors);
                app.MapPost("/buy/{sku}", Buy);
                // The page takes over Ctrl+C and the signal that stops a service. Either one ends the app.
                app.Lifetime.ApplicationStopping.Register(Quit);
                app.Start();
                return null;
            }
            catch (IOException error)
            {
                return error.Message;
            }
        }

        // On macOS and Windows, a program listening on every address does not stop us listening on
        // localhost, and we would take its local visitors. So ask first whether anything answers.
        private static bool InUse()
        {
            return Answers(IPAddress.Loopback) || Answers(IPAddress.IPv6Loopback);
        }

        // Gives up after half a second: Windows takes about two to refuse a closed port, and a program
        // that never accepts must not hold the machine up.
        private static bool Answers(IPAddress address)
        {
            try
            {
                using (TcpClient probe = new TcpClient(address.AddressFamily))
                {
                    return probe.ConnectAsync(address, Port).Wait(500);
                }
            }
            catch (Exception error) when (error is SocketException || error is AggregateException)
            {
                return false;
            }
        }

        private static void Quit()
        {
            Environment.Exit(0);
        }

        private static void LimitBody(KestrelServerOptions options)
        {
            options.Limits.MaxRequestBodySize = 1024;
        }

        private IResult Page()
        {
            return Results.Bytes(_html, "text/html; charset=utf-8");
        }

        // An open page sends the random name it picked, so the machine can count the open pages.
        private IResult Stock(string? page)
        {
            if (page != null)
            {
                Seen(page);
            }

            return Results.Json(new StockReport(_machine, _photon));
        }

        // How many pages are open right now. Any website may read the number, so a slide shown
        // somewhere else can count the people looking. It tells nothing else.
        private IResult Visitors(HttpResponse response)
        {
            response.Headers["Access-Control-Allow-Origin"] = "*";
            response.Headers["Cache-Control"] = "no-store";

            lock (_pages)
            {
                ForgetClosed(DateTime.UtcNow);
                return Results.Json(new VisitorCount(_pages.Count));
            }
        }

        private void Seen(string page)
        {
            if (page.Length == 0 || page.Length > 32)
            {
                return;
            }

            DateTime now = DateTime.UtcNow;

            lock (_pages)
            {
                ForgetClosed(now);

                if (_pages.Count < MostPages || _pages.ContainsKey(page))
                {
                    _pages[page] = now;
                }
            }
        }

        private void ForgetClosed(DateTime now)
        {
            List<string> closed = new List<string>();

            foreach (KeyValuePair<string, DateTime> page in _pages)
            {
                if (now - page.Value > StillOpen)
                {
                    closed.Add(page.Key);
                }
            }

            foreach (string page in closed)
            {
                _pages.Remove(page);
            }
        }

        // Sells one can. Two phones buying the last can at once: the machine's lock lets one of
        // them have it, and the other gets slot_empty.
        private IResult Buy(string sku)
        {
            try
            {
                _machine.Sell(sku);
            }
            catch (MachineException refused)
            {
                return Results.Json(new Refusal(refused), statusCode: 409);
            }

            return Results.Json(new StockReport(_machine, _photon));
        }
    }

    // What the page reads once a second.
    class StockReport
    {
        public StockReport(SodaMachine machine, PhotonConnection? photon)
        {
            Stock = machine.Stock();
            Jammed = machine.Jammed;
            Restocks = machine.Restocks;
            Locked = machine.BuyingLocked;
            Connected = photon != null && photon.Status == "connected";
            Version = Program.Version;
        }

        public Dictionary<string, int> Stock { get; }
        public bool Jammed { get; }
        public int Restocks { get; }

        // Whether the operator has locked buying, so the page says buying opens soon.
        public bool Locked { get; }

        // Whether the machine is connected to Photon, so the page only says the operator was alerted when it was.
        public bool Connected { get; }

        // The version Photon Now installed, so the page shows an update as it lands. Null when the
        // app was started some other way.
        public string? Version { get; }
    }

    // What /visitors answers.
    class VisitorCount
    {
        public VisitorCount(int visitors)
        {
            Visitors = visitors;
        }

        // How many pages asked for the stock in the last few seconds.
        public int Visitors { get; }
    }

    class Refusal
    {
        public Refusal(MachineException refused)
        {
            Error = refused.Code;
            Message = refused.Message;
        }

        public string Error { get; }
        public string Message { get; }
    }

    // What Photon Now installed this copy with: the photon-app.json beside it, which an update
    // archive carries. A copy started some other way, such as from the Docker image or with
    // dotnet run, has none.
    class Installed
    {
        public string? Application { get; private set; }
        public string? Version { get; private set; }

        // The folder photon-app.json names in "logs", which View logs in the dashboard reads.
        public string? LogFolder { get; private set; }

        public static Installed Read()
        {
            Installed installed = new Installed();
            JsonObject? manifest;

            try
            {
                manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "photon-app.json"))) as JsonObject;
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is JsonException)
            {
                return installed;
            }

            if (manifest != null)
            {
                installed.Application = Text(manifest["application"]);
                installed.Version = Text(manifest["version"]);

                string? logs = Text(manifest["logs"]);
                if (logs != null)
                {
                    // A path inside the app's folder, or a full one, which Combine keeps as it is.
                    installed.LogFolder = Path.Combine(AppContext.BaseDirectory, logs);
                }
            }

            return installed;
        }

        private static string? Text(JsonNode? value)
        {
            string? text;
            JsonValue? json = value as JsonValue;

            if (json != null && json.TryGetValue(out text) && text.Trim().Length > 0)
            {
                return text.Trim();
            }

            return null;
        }
    }

    // The lines "What is happening" shows, kept in soda-machine.log in the log folder. Past 1 MB the
    // file becomes soda-machine.log.1 and a new one starts, so it never fills the disk.
    class LogFile
    {
        private const long Largest = 1024 * 1024;

        private readonly string _folder;
        private readonly string _path;
        private readonly object _gate = new object();
        private bool _failing;

        public LogFile(string folder)
        {
            _folder = folder;
            _path = Path.Combine(folder, "soda-machine.log");
        }

        // Returns why the line could not be written, once until a line is written again, and null
        // otherwise. Each line opens and closes the file, so a reader never finds it held open.
        public string? Write(string line)
        {
            lock (_gate)
            {
                try
                {
                    Directory.CreateDirectory(_folder);

                    FileInfo file = new FileInfo(_path);
                    if (file.Exists && file.Length > Largest)
                    {
                        File.Move(_path, _path + ".1", true);
                    }

                    File.AppendAllText(_path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + line + Environment.NewLine);
                    _failing = false;
                    return null;
                }
                catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
                {
                    if (_failing)
                    {
                        return null;
                    }

                    _failing = true;
                    return "The log cannot be written: " + error.Message;
                }
            }
        }
    }

    // The screen for the soda command, which shows it in a terminal of its own, such as one opened on
    // the device from the dashboard. It matters when Photon Now starts the app: then no one sees its
    // own screen. It listens on this computer only, on port 8001, and a viewer's keys work as the
    // keyboard's do.
    class ScreenShare
    {
        public const int Port = 8001;

        // Enough for anyone watching. Past it a viewer is turned away, so a stuck one cannot pile up.
        private const int MostViewers = 8;

        // Clear the terminal and hide its cursor, then the screen.
        private const string Top = "\u001b[?25l\u001b[H\u001b[2J";

        private readonly Action<char> _press;
        private readonly List<Viewer> _viewers = new List<Viewer>();
        private string _screen = "";

        public ScreenShare(Action<char> press)
        {
            _press = press;
        }

        // Returns null once it listens, or why it could not, such as another program using the port.
        public string? Start()
        {
            try
            {
                TcpListener listener = new TcpListener(IPAddress.Loopback, Port);
                listener.Start();
                Task.Run(() => AcceptAsync(listener));
                return null;
            }
            catch (SocketException error)
            {
                return error.Message;
            }
        }

        // Never waits for a viewer: each one is sent the newest screen when it is ready for it.
        public void Show(string screen)
        {
            string frame = Top + screen.Replace("\r\n", "\n").Replace("\n", "\r\n");

            lock (_viewers)
            {
                _screen = frame;

                foreach (Viewer viewer in _viewers)
                {
                    viewer.Show(frame);
                }
            }
        }

        private async Task AcceptAsync(TcpListener listener)
        {
            while (true)
            {
                TcpClient client = await listener.AcceptTcpClientAsync();
                Viewer viewer = new Viewer(client);
                bool room;

                lock (_viewers)
                {
                    room = _viewers.Count < MostViewers;
                    if (room)
                    {
                        _viewers.Add(viewer);
                        viewer.Show(_screen);
                    }
                }

                if (room)
                {
                    _ = ServeAsync(viewer);
                }
                else
                {
                    client.Dispose();
                }
            }
        }

        // Sends the screen and reads the viewer's keys until either side ends.
        private async Task ServeAsync(Viewer viewer)
        {
            try
            {
                await Task.WhenAny(viewer.SendAsync(), ReadKeysAsync(viewer));
            }
            catch (Exception)
            {
                // The viewer went away.
            }
            finally
            {
                lock (_viewers)
                {
                    _viewers.Remove(viewer);
                }

                viewer.Close();
            }
        }

        private async Task ReadKeysAsync(Viewer viewer)
        {
            byte[] keys = new byte[64];

            while (true)
            {
                int read = await viewer.Stream.ReadAsync(keys, 0, keys.Length);
                if (read == 0)
                {
                    return;
                }

                for (int i = 0; i < read; i++)
                {
                    _press((char)keys[i]);
                }
            }
        }

        class Viewer
        {
            private readonly TcpClient _client;
            private readonly SemaphoreSlim _ready = new SemaphoreSlim(0);
            private string? _next;
            private bool _closed;

            public Viewer(TcpClient client)
            {
                _client = client;
                Stream = client.GetStream();
            }

            public NetworkStream Stream { get; }

            public void Show(string frame)
            {
                lock (_ready)
                {
                    bool waiting = _next != null;
                    _next = frame;
                    if (!waiting)
                    {
                        _ready.Release();
                    }
                }
            }

            public async Task SendAsync()
            {
                while (true)
                {
                    await _ready.WaitAsync();
                    string frame;

                    lock (_ready)
                    {
                        if (_closed)
                        {
                            return;
                        }

                        frame = _next ?? "";
                        _next = null;
                    }

                    byte[] bytes = Encoding.UTF8.GetBytes(frame);
                    await Stream.WriteAsync(bytes, 0, bytes.Length);
                }
            }

            // Ends the send loop too, which would otherwise wait for a screen forever.
            public void Close()
            {
                lock (_ready)
                {
                    _closed = true;
                }

                _ready.Release();
                _client.Dispose();
            }
        }
    }
}
