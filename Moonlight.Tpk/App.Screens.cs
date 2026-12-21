using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Moonlight.Core;
using Moonlight.Core.Http;
using Moonlight.Tpk.Ui;
using static Moonlight.Tpk.I18n;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;
using Path = System.IO.Path;

namespace Moonlight.Tpk
{
    partial class App
    {
        /// <summary>What the last serverinfo said about a saved host.</summary>
        sealed class HostState
        {
            public string Text = T("checking…");
            public Color Color = Theme.Faint;
            public bool Online, Paired;
            /// <summary>The last serverinfo did not get an answer (not "checking…" any more).</summary>
            public bool Offline;
            public ServerInfo Info;
        }

        readonly ConcurrentDictionary<string, HostState> _hostState = new ConcurrentDictionary<string, HostState>();
        readonly Dictionary<string, (TextLabel text, View dot)> _hostPills = new Dictionary<string, (TextLabel, View)>();
        List<DiscoveredHost> _discovered = new List<DiscoveredHost>();
        bool _discovering;
        int _gridGeneration;   // grows with every grid screen; late box art for an old screen is dropped

        HostState StateOf(SavedHost h) => _hostState.GetOrAdd(HostKey(h.Address, h.HttpPort), _ => new HostState());

        // ---------------------------------------------------------------- hosts (home)

        void ShowHosts(int focusRow = -1, int focusCol = 0)
        {
            bool same = _screen == "hosts";
            if (focusRow < 0) { focusRow = same ? Math.Max(0, _grid.Row) : 0; focusCol = same ? Math.Max(0, _grid.Column) : 0; }
            _screen = "hosts";
            _gridGeneration++;
            ShowLayer(grid: true);
            _headerTitle.Text = "Vibelight";
            _headerSub.Text = _identityError != null ? T("This TV's client certificate could not be created: {0}", _identityError)
                            : _identity == null ? T("Preparing this TV's client certificate (the first time takes a few seconds)…")
                            : OpenedFromApps2Samsung ? T("Apps2Samsung stays behind and hides the video: open Vibelight from the TV's app list")
                            : T("Stream games and your desktop from your PC (Sunshine, Apollo or Vibepollo)");
            _hints.Set(("◀▶▲▼", T("Move")), ("OK", T("Open")), ("BACK", T("Exit")));
            ShowNewVersionNotice();

            _grid.Clear();
            _grid.ViewTop = 200;
            _grid.ViewBottom = 980;
            _grid.Back = ExitOnSecondBack;
            _hostPills.Clear();

            var hosts = _grid.AddRow(T("Your PCs"), 300, 300, 330, 32);
            foreach (var h in _store.All())
            {
                var host = h;
                var st = StateOf(host);
                var card = new View();
                card.Add(Kit.Icon("pc", 95, 34, 110, Theme.Text));
                card.Add(Kit.Label(16, 162, 268, 44, host.Name ?? host.Address, 30, Theme.Text, true, HorizontalAlignment.Center));
                card.Add(Kit.Label(16, 204, 268, 32, host.Address + (host.HttpPort != 47989 ? ":" + host.HttpPort : ""), 22, Theme.Subtle, false, HorizontalAlignment.Center));
                var pill = Kit.Box(40, 256, 220, 44, new Color(0f, 0f, 0f, 0.35f), 22);
                var dot = Kit.Box(20, 16, 12, 12, st.Color, 6);
                var text = Kit.Label(42, 0, 170, 44, st.Text, 22, Theme.Text);
                pill.Add(dot);
                pill.Add(text);
                card.Add(pill);
                _hostPills[HostKey(host.Address, host.HttpPort)] = (text, dot);
                _grid.Add(hosts, card, () => OpenHost(host));
            }
            foreach (var d in _discovered)
            {
                if (_store.Find(d.Address, d.Port) != null) continue;
                var found = d;
                var card = new View();
                card.Add(Kit.Icon("pc", 95, 34, 110, Theme.Dim));
                card.Add(Kit.Label(16, 162, 268, 44, found.Name, 30, Theme.Text, true, HorizontalAlignment.Center));
                card.Add(Kit.Label(16, 204, 268, 32, found.Address, 22, Theme.Subtle, false, HorizontalAlignment.Center));
                card.Add(Kit.Pill(64, 256, T("New · pair"), Theme.Amber));
                _grid.Add(hosts, card, () => ShowPair(found.Address, found.Port, found.Name));
            }
            var add = new View();
            add.Add(Kit.Icon("add", 105, 50, 90, Theme.Dim));
            add.Add(Kit.Label(16, 170, 268, 44, T("Add a PC"), 30, Theme.Text, true, HorizontalAlignment.Center));
            add.Add(Kit.Label(16, 212, 268, 60, T("by its IP address"), 22, Theme.Subtle, false, HorizontalAlignment.Center));
            _grid.Add(hosts, add, ShowAddHost);

            var actions = _grid.AddRow(null, 720, 300, 96, 32);
            ActionTile(actions, "search", _discovering ? T("Searching…") : T("Search again"), Discover);
            ActionTile(actions, "settings", T("Settings"), () => ShowSettings(() => ShowHosts(1, 1)));
            ActionTile(actions, "gamepad", T("Input test"), ShowInputTest);
            ActionTile(actions, "log", T("Log"), () => ShowLog(0));
            ActionTile(actions, "power", T("Exit"), Exit);

            var c = _settings.ToConfig();
            var info = Kit.Label(Theme.Margin, 870, 1680, 40,
                T("Stream: {0}×{1} · {2} fps · {3} Mbps · {4}", c.Width, c.Height, c.Fps, c.BitrateKbps / 1000, Settings.CodecName(c.Codec)) +
                " · " + (_settings.LowLatency ? T("low latency") : T("synced, {0} ms buffer", _settings.TargetLeadMs)) +
                (_settings.TvGameMode ? " · " + T("game mode") : ""), 24, Theme.Faint);
            _grid.Root.Add(info);

            _grid.Layout();
            _grid.FocusAt(focusRow, focusCol);
        }

        void ActionTile(TileRow row, string icon, string text, Action activate)
        {
            var v = new View();
            v.Add(Kit.Icon(icon, 28, (row.TileHeight - 48) / 2, 48, Theme.Text));
            var label = Kit.Label(96, 0, row.TileWidth - 112, row.TileHeight, text, 28, Theme.Text, true);
            Kit.FitWidth(label);
            v.Add(label);
            _grid.Add(row, v, activate);
        }

        void Discover()
        {
            if (_discovering) return;
            _discovering = true;
            if (_screen == "hosts") ShowHosts();
            Background(async () =>
            {
                List<DiscoveredHost> found;
                try { found = await MdnsBrowser.BrowseAsync(3000); }
                catch (Exception e) { Log.Warn("discovery: " + e.Message); found = new List<DiscoveredHost>(); }
                // One entry per address and port (a host answers on every interface).
                found = found.GroupBy(h => HostKey(h.Address, h.Port)).Select(g => g.First()).ToList();
                Post(() =>
                {
                    _discovering = false;
                    int before = _discovered.Count;
                    _discovered = found;
                    if (_screen == "hosts") ShowHosts();
                });
            });
        }

        /// <summary>Asks every saved host for its state (online, paired, running app) and updates the cards in place.</summary>
        void RefreshHosts()
        {
            if (_screen == "hosts") ShowHosts();
            if (_identity == null) return;
            foreach (var h in _store.All())
            {
                var host = h;
                Background(async () =>
                {
                    var st = new HostState();
                    try
                    {
                        using var http = NewHttp(host);
                        var info = await http.GetServerInfoAsync();
                        st.Info = info;
                        st.Online = true;
                        st.Paired = info.Paired;
                        if (!info.Paired) { st.Text = T("Not paired"); st.Color = Theme.Amber; }
                        else if (info.CurrentGame != 0) { st.Text = T("Playing"); st.Color = Theme.Accent; }
                        else { st.Text = T("Online"); st.Color = Theme.Green; }
                        if (!string.IsNullOrEmpty(info.Mac) && info.Mac != host.Mac) { host.Mac = info.Mac; _store.Save(host); }
                    }
                    catch (Exception e)
                    {
                        bool unpaired = e is GameStreamException g && g.StatusCode == 401;
                        st.Online = unpaired;
                        st.Offline = !unpaired;
                        st.Text = unpaired ? T("Not paired") : T("Offline");
                        st.Color = unpaired ? Theme.Amber : Theme.Faint;
                    }
                    string key = HostKey(host.Address, host.HttpPort);
                    _hostState[key] = st;
                    Post(() =>
                    {
                        if (_screen == "hosts" && _hostPills.TryGetValue(key, out var pill))
                        {
                            pill.text.Text = st.Text;
                            pill.dot.BackgroundColor = st.Color;
                        }
                    });
                });
            }
        }

        /// <summary>A PC chosen before the client certificate was ready (it takes 1.7 s at start); opened when it is.</summary>
        SavedHost _openWhenReady;

        void OpenHost(SavedHost host)
        {
            if (_identity == null)
            {
                if (_identityError != null) { _toast.Show(T("This TV's client certificate could not be created")); return; }
                _openWhenReady = host;
                _toast.Show(T("Preparing this TV's client certificate…"));
                return;
            }
            var st = StateOf(host);
            if (st.Info == null && !st.Online && st.Offline) { OfflineOrWake(host); return; }
            ShowApps(host);
        }

        long _exitBackAt = -10000;

        /// <summary>BACK on the PC list exits only when pressed twice within 2.5 s, so a stray press on a gamepad does not close the app.</summary>
        void ExitOnSecondBack()
        {
            if (Clock.Milliseconds - _exitBackAt < 2500) { Exit(); return; }
            _exitBackAt = Clock.Milliseconds;
            _toast.Show(T("Press BACK again to exit"), 2500);
        }

        static bool CanWake(SavedHost host) => !string.IsNullOrEmpty(host.Mac) && host.Mac != "00:00:00:00:00:00";

        /// <summary>A PC that does not answer: woken by itself if so set for it (brightcraft's automatic Wake-on-LAN).</summary>
        void OfflineOrWake(SavedHost host)
        {
            if (host.AutoWake && CanWake(host)) WakeHost(host);
            else ShowOffline(host);
        }

        void ShowOffline(SavedHost host)
        {
            _screen = "message";
            ShowLayer(grid: false);
            _hints.Set(("▲▼", T("Choose")), ("OK", T("Select")), ("BACK", T("Back")));
            bool canWake = CanWake(host);
            var items = new List<MenuItem>();
            if (canWake)
            {
                items.Add(new MenuItem(T("Wake it up (Wake-on-LAN)"), () => WakeHost(host)) { Icon = "power" });
                items.Add(new MenuItem(T("Always wake it by itself"), () => { host.AutoWake = !host.AutoWake; _store.Save(host); _menu.Redraw(); })
                {
                    Value = () => host.AutoWake ? T("On") : T("Off"),
                    Help = T("Opening this PC while it is off sends the Wake-on-LAN packet straight away and waits for it."),
                });
            }
            items.Add(new MenuItem(T("Try again"), () => ShowApps(host)) { Icon = "search" });
            items.Add(new MenuItem(T("Change its address"), () => ShowEditHost(host, () => ShowOffline(host)))
            {
                Icon = "settings",
                Help = T("When the PC's address or its host's port changed. It stays paired: the TV checks that it is the same PC."),
            });
            items.Add(new MenuItem(T("Forget this PC"), () => ForgetHost(host)) { Icon = "trash" });
            items.Add(new MenuItem(T("Back"), () => ShowHosts()));
            _menu.Show(T("{0} is offline", host.Name ?? host.Address),
                T("The PC at {0} did not answer. Check that it is on, awake and that its host (Sunshine, Apollo or Vibepollo) is running.", host.Address) +
                (canWake ? " " + T("If Wake-on-LAN is enabled in its BIOS and network card, the TV can wake it.") : ""),
                items, () => ShowHosts(), 0, infoLines: 3, icon: "pc");
        }

        const int WakeTimeoutMs = 120_000, WakePollMs = 3000, WakeResendMs = 15_000;
        CancellationTokenSource _wakeCts;

        /// <summary>
        /// Sends the magic packet and waits for the PC: asks it every 3 s for up to 2 minutes, sends the packet again
        /// every 15 s (a sleeping network card or a switch can miss one), and opens its apps as soon as it answers.
        /// </summary>
        void WakeHost(SavedHost host)
        {
            _wakeCts?.Cancel();
            var cts = new CancellationTokenSource();
            _wakeCts = cts;
            string name = host.Name ?? host.Address;
            Action stop = () => { cts.Cancel(); if (_wakeCts == cts) _wakeCts = null; ShowHosts(); };
            _screen = "message";
            ShowLayer(grid: false);
            _hints.Set(("OK", T("Select")), ("BACK", T("Stop waiting")));
            _menu.Show(T("Waking {0}", name), WakeInfo(host, 0), new List<MenuItem> { new MenuItem(T("Stop waiting"), stop) { Icon = "power" } },
                stop, 0, infoLines: 3, icon: "pc");
            Log.Info($"wake-on-lan: waking {name} ({host.Mac})");
            Background(async () =>
            {
                long start = Clock.Milliseconds, lastSend = -WakeResendMs;
                while (!cts.IsCancellationRequested)
                {
                    long elapsed = Clock.Milliseconds - start;
                    if (elapsed >= WakeTimeoutMs) break;
                    if (elapsed - lastSend >= WakeResendMs) { WakeOnLan.Send(host.Mac, host.Address); lastSend = elapsed; }
                    Post(() => { if (_wakeCts == cts) _menu.SetInfo(WakeInfo(host, elapsed)); });
                    bool answered = false;
                    try
                    {
                        using var poll = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                        poll.CancelAfter(WakePollMs - 500);
                        using var http = NewHttp(host);
                        await http.GetServerInfoAsync(poll.Token);
                        answered = true;
                    }
                    catch (GameStreamException) { answered = true; }   // it answers, even if only to refuse
                    catch (Exception) { }
                    if (answered)
                    {
                        long took = Clock.Milliseconds - start;
                        Log.Info($"wake-on-lan: {name} answered after {took / 1000} s");
                        Post(() =>
                        {
                            if (_wakeCts != cts) return;
                            _wakeCts = null;
                            _toast.Show(T("{0} is awake", name));
                            ShowApps(host);
                        });
                        return;
                    }
                    long wait = WakePollMs - (Clock.Milliseconds - start - elapsed);
                    if (wait > 0) { try { await Task.Delay((int)wait, cts.Token); } catch (OperationCanceledException) { } }
                }
                if (cts.IsCancellationRequested) { Log.Info("wake-on-lan: stopped waiting"); return; }
                Log.Info($"wake-on-lan: {name} did not answer in {WakeTimeoutMs / 1000} s");
                Post(() =>
                {
                    if (_wakeCts != cts) return;
                    _wakeCts = null;
                    _hints.Set(("▲▼", T("Choose")), ("OK", T("Select")), ("BACK", T("Back")));
                    _menu.Show(T("{0} did not wake up", name),
                        T("No answer in {0} minutes. Wake-on-LAN has to be enabled in the PC's BIOS or UEFI and in its " +
                          "network card (\"Wake on Magic Packet\"), and the PC must be on a cable: over Wi-Fi most PCs cannot be woken.", WakeTimeoutMs / 60000),
                        new List<MenuItem>
                        {
                            new MenuItem(T("Send it again and wait"), () => WakeHost(host)) { Icon = "power" },
                            new MenuItem(T("Try to connect"), () => ShowApps(host)) { Icon = "search" },
                            new MenuItem(T("Back"), () => ShowHosts()),
                        }, () => ShowHosts(), 0, infoLines: 4, icon: "pc");
                });
            });
        }

        static string WakeInfo(SavedHost host, long elapsedMs) =>
            T("Wake-on-LAN packet sent to {0}. Waiting for the PC to answer: {1} s of {2}. Vibelight opens its apps as soon as it does.",
              host.Mac, elapsedMs / 1000, WakeTimeoutMs / 1000);

        void ForgetHost(SavedHost host)
        {
            _store.Remove(host);
            _hostState.TryRemove(HostKey(host.Address, host.HttpPort), out _);
            Background(async () => { try { using var http = NewHttp(host); await http.UnpairAsync(); } catch { } });
            _toast.Show(T("{0} forgotten", host.Name ?? host.Address));
            ShowHosts(0, 0);
        }

        void ConfirmForgetAll(Action back)
        {
            var hosts = _store.All();
            _screen = "message";
            ShowLayer(grid: false);
            _hints.Set(("▲▼", T("Choose")), ("OK", T("Select")), ("BACK", T("Cancel")));
            _menu.Show(T("Forget all PCs?"),
                hosts.Count == 1 ? T("The paired PC will have to be paired again with a PIN.") : T("{0} paired PCs will have to be paired again with a PIN.", hosts.Count),
                new List<MenuItem>
                {
                    new MenuItem(T("Cancel"), back),
                    new MenuItem(T("Forget them all"), () =>
                    {
                        foreach (var host in hosts)
                        {
                            _store.Remove(host);
                            _hostState.TryRemove(HostKey(host.Address, host.HttpPort), out _);
                            var h = host;
                            Background(async () => { try { using var http = NewHttp(h); await http.UnpairAsync(); } catch { } });
                        }
                        Log.Info($"hosts: forgot all {hosts.Count}");
                        _toast.Show(hosts.Count == 1 ? T("1 PC forgotten") : T("{0} PCs forgotten", hosts.Count));
                        ShowHosts(0, 0);
                    }) { Icon = "trash" },
                }, back, 0, infoLines: 2, icon: "trash");
        }

        AddressPicker _addressPicker;

        void ShowAddHost()
        {
            _screen = "add";
            ShowLayer(grid: false);
            if (_addressPicker == null) _addressPicker = new AddressPicker { Changed = AddHostHints };
            _editingHost = null;
            _addressPicker.Connect = AddHost;
            _menu.Show(T("Add a PC"), AddHostInfo(), new List<MenuItem>(), () => ShowHosts(), 0, infoLines: 4, icon: "add",
                       content: _addressPicker);
            _addressPicker.Start();
        }

        /// <summary>The saved PC whose address the picker is changing, or null when it adds one.</summary>
        SavedHost _editingHost;

        /// <summary>The address picker with a saved PC's address and port, to change them (the WebRTC client's "edit").</summary>
        void ShowEditHost(SavedHost host, Action back)
        {
            _screen = "add";
            ShowLayer(grid: false);
            if (_addressPicker == null) _addressPicker = new AddressPicker { Changed = AddHostHints };
            _editingHost = host;
            _addressPicker.Connect = (address, port) => MoveHost(host, address, port, back);
            _addressPicker.Preset(host.Address, host.HttpPort);
            _menu.Show(T("Address of {0}", host.Name ?? host.Address), AddHostInfo(), new List<MenuItem>(), back, 0, infoLines: 4, icon: "pc",
                       content: _addressPicker);
            _addressPicker.Start(T("Save and connect"));
        }

        /// <summary>Saves the new address and opens the PC there; the pinned certificate makes sure it is the same PC.</summary>
        void MoveHost(SavedHost host, string address, int port, Action back)
        {
            if (!IsPcAddress(address, port)) return;
            string before = host.Address + ":" + host.HttpPort;
            if (string.Equals(host.Address, address, StringComparison.OrdinalIgnoreCase) && host.HttpPort == port) { ShowApps(host); return; }
            var oldKey = HostKey(host.Address, host.HttpPort);
            bool moved;
            try { moved = _store.Move(host, address, port); }
            catch (Exception e)
            {
                Log.Warn("hosts: could not change the address: " + e.Message);
                _toast.Show(T("Could not save the new address: {0}", e.Message), 8000);
                return;
            }
            if (!moved)
            {
                _toast.Show(T("Another saved PC already has the address {0}", address + ":" + port), 6000);
                return;
            }
            _hostState.TryRemove(oldKey, out _);
            _editingHost = null;
            Log.Info($"hosts: {host.Name ?? "a PC"} moved from {before} to {address}:{port}");
            _toast.Show(T("{0} saved at {1}", host.Name ?? address, address + ":" + port));
            ShowApps(host);
        }

        string AddHostInfo() => _addressPicker.IPv6
            ? T("OK on a group changes it digit by digit: ◀▶ choose the digit and ▲▼ change it (0 to f); a USB keyboard can type a to f. " +
                "fe80:: addresses work when the PC is on the same network as the TV. The PC's host has to listen on IPv6 as well: " +
                "in Sunshine, Network › Address Family › IPv4+IPv6.")
            : T("Choose a box with ◀▶, press OK and change its number with ▲▼ (hold the key to go faster), or type it with the number keys; " +
                "▲ goes up to IPv4 / IPv6. Sunshine's port is 47989 unless you changed it. The PC's address is in Sunshine's Web UI " +
                "and in Windows' network settings.");

        void AddHostHints()
        {
            if (_screen != "add") return;
            var p = _addressPicker;
            _menu.SetInfo(AddHostInfo());
            if (p.OnMode) _hints.Set(("◀▶", "IPv4 / IPv6"), ("▼", T("Address")), ("BACK", T("Back")));
            else if (p.OnButton) _hints.Set(("OK", _editingHost != null ? T("Save") : T("Connect")), ("▲", T("Address")), ("BACK", T("Back")));
            else if (p.Editing && p.IPv6 && !p.OnPort) _hints.Set(("▲▼", "0 – f"), ("◀▶", T("Digit")), ("OK", T("Done")));
            else if (p.Editing) _hints.Set(("▲▼", "+1 / −1"), ("◀▶", T("Box")), ("0-9", T("Type")), ("OK", T("Done")));
            else _hints.Set(("◀▶", T("Box")), ("OK", T("Change")), ("0-9", T("Type")), ("▲", "IPv4 / IPv6"), ("▼", T("Connect")),
                            ("BACK", T("Back")));
        }

        void AddHost(string address, int port)
        {
            if (!IsPcAddress(address, port)) return;
            var saved = _store.Find(address, port);
            if (saved != null && saved.ServerCertificate != null) ShowApps(saved);
            else ShowPair(address, port, address);
        }

        /// <summary>Whether the picker's address can be a PC's; if not, a notice says what to change.</summary>
        bool IsPcAddress(string address, int port)
        {
            if (_addressPicker.IPv6)
            {
                // The PC's part of the address is its last four groups: all zero is the network, never a PC.
                var ip = IPAddress.Parse(address);
                if (ip.Equals(IPAddress.IPv6Any) || ip.IsIPv6Multicast || IPAddress.IsLoopback(ip) || port < 1)
                {
                    _toast.Show(T("{0} is not a PC's address", LocalNetwork.ForUrl(address) + ":" + port));
                    return false;
                }
                if (ip.GetAddressBytes().Skip(8).All(b => b == 0))
                {
                    _toast.Show(T("{0} is not a PC: change the last four groups to the PC's", address));
                    return false;
                }
            }
            else
            {
                // The boxes start at 192.168.1.0, which is the network itself; .255 is its broadcast address.
                if (address.StartsWith("0.", StringComparison.Ordinal) || port < 1)
                {
                    _toast.Show(T("{0} is not a PC's address", address + ":" + port));
                    return false;
                }
                if (address.EndsWith(".0", StringComparison.Ordinal) || address.EndsWith(".255", StringComparison.Ordinal))
                {
                    _toast.Show(T("{0} is not a PC: change the last number to the PC's", address));
                    return false;
                }
            }
            return true;
        }

        // ---------------------------------------------------------------- pairing

        void ShowPair(string address, int port, string name)
        {
            if (_identity == null) { _toast.Show(T("The client certificate is not ready yet")); return; }
            _screen = "pair";
            ShowLayer(grid: false);
            _hints.Set(("OK", T("Cancel")), ("BACK", T("Cancel")));
            string pin = Pairing.NewPin();
            var cts = new CancellationTokenSource();
            Action cancel = () =>
            {
                cts.Cancel();
                ShowHosts(0, 0);
                // Otherwise the host keeps the request, and the next PIN typed there goes to it instead of a new one.
                var identity = _identity;
                Background(async () => { using var h = new NvHttp(address, identity, port); await Pairing.AbortAsync(h, DeviceName); });
            };
            // The Web UI is on the HTTP port + 1 (47990 for 47989; Sunshine instances with other ports keep that offset).
            _menu.Show(T("Pair with {0}", name),
                T("On the PC, open the Web UI of this host (https://{0}:{1}), go to PIN and enter this code. This TV appears as “{2}”. " +
                  "Pairing is needed only once.", LocalNetwork.ForUrl(address), port + 1, DeviceName),
                new List<MenuItem> { new MenuItem(T("Cancel"), cancel) }, cancel, 0, infoLines: 3, icon: "lock",
                hero: string.Join("  ", pin.ToCharArray()));
            Log.Info($"pairing: {name} at {address}:{port}, PIN shown; its Web UI should be on port {port + 1}");
            Background(async () =>
            {
                try
                {
                    using var http = new NvHttp(address, _identity, port);
                    var info = await http.GetServerInfoAsync(cts.Token);
                    Log.Info($"pairing: {info.HostName} answers (Sunshine {info.IsSunshine}, version {info.AppVersion}, paired {info.Paired})");
                    var cert = await Pairing.PairAsync(http, pin, DeviceName, cts.Token);
                    var saved = _store.Find(address, port) ?? new SavedHost { Address = address, HttpPort = port };
                    saved.ServerCertificate = cert;
                    saved.Name = info.HostName ?? name;
                    saved.Mac = info.Mac;
                    _store.Save(saved);
                    _hostState[HostKey(address, port)] = new HostState { Text = T("Online"), Color = Theme.Green, Online = true, Paired = true, Info = info };
                    Log.Info($"paired with {saved.Name} at {address}:{port}");
                    Post(() =>
                    {
                        if (cts.IsCancellationRequested) return;
                        _toast.Show(T("Paired with {0}", saved.Name));
                        ShowApps(saved);
                    });
                }
                catch (Exception e)
                {
                    if (cts.IsCancellationRequested) return;
                    Log.Warn("pairing: " + e.Message);
                    Post(() => ShowMessage(T("Pairing failed"), e.Message, () => ShowHosts(0, 0), "lock"));
                }
            });
        }

        // ---------------------------------------------------------------- apps

        void ShowApps(SavedHost host)
        {
            _screen = "connecting";
            ShowLayer(grid: false);
            _hints.Set(("BACK", T("Back")));
            _menu.Show(host.Name ?? host.Address, T("Connecting to {0}…", host.Address), new List<MenuItem>(), () => ShowHosts(), icon: "pc");
            Background(async () =>
            {
                try
                {
                    using var http = NewHttp(host);
                    var info = await http.GetServerInfoAsync();
                    if (!info.Paired)
                    {
                        Post(() => ShowPair(host.Address, host.HttpPort, host.Name ?? host.Address));
                        return;
                    }
                    var apps = await http.GetAppListAsync();
                    var st = StateOf(host);
                    st.Info = info; st.Online = true; st.Paired = true;
                    st.Offline = false;
                    st.Text = info.CurrentGame != 0 ? T("Playing") : T("Online");
                    st.Color = info.CurrentGame != 0 ? Theme.Accent : Theme.Green;
                    Post(() => { if (_screen == "connecting") ShowAppList(host, info, apps); });
                }
                catch (Exception e)
                {
                    Log.Warn("apps: " + e.Message);
                    Post(() =>
                    {
                        if (_screen != "connecting") return;
                        var st = StateOf(host);
                        st.Text = T("Offline"); st.Color = Theme.Faint; st.Online = false; st.Offline = true; st.Info = null;
                        OfflineOrWake(host);
                    });
                }
            });
        }

        void ShowAppList(SavedHost host, ServerInfo info, List<AppEntry> apps, int focusRow = 1, int focusCol = -1)
        {
            if (_settings.AppOrder == 1) apps = apps.OrderBy(a => a.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
            else if (_settings.AppOrder == 2) apps = apps.OrderByDescending(a => a.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
            // moonlight-tv's starred and hidden apps: favorites first (OrderBy keeps the order within each group), hidden
            // ones left out unless "Show hidden apps" is on in Organize apps.
            var shown = apps.Where(a => _showHiddenApps || !host.Hidden.Contains(a.Key) || a.Id == info.CurrentGame)
                            .OrderBy(a => host.Favorites.Contains(a.Key) ? 0 : 1).ToList();
            _screen = "apps";
            int generation = ++_gridGeneration;
            ShowLayer(grid: true);
            string running = apps.FirstOrDefault(a => a.Id == info.CurrentGame)?.Title;
            _headerTitle.Text = host.Name ?? host.Address;
            _headerSub.Text = $"{info.HostKind} {info.AppVersion} · {host.Address}" +
                              (running != null ? " · " + T("playing {0}", running) : "") +
                              (info.MayLaunch ? "" : " · " + T("may not start apps"));
            if (!info.MayLaunch)
                _toast.Show(T("This PC lets the TV watch, not start apps: allow it in its Web UI (Client Management)"), 8000);
            _hints.Set(("◀▶▲▼", T("Move")), ("OK", T("Play")), ("BACK", T("PCs")));

            _grid.Clear();
            _grid.ViewTop = 330;
            _grid.ViewBottom = 990;
            _grid.Back = () => { ShowHosts(0, 0); RefreshHosts(); };

            var c = _settings.ToConfig();
            var bar = _grid.AddRow(null, 190, 380, 84, 28, isFixed: true);
            if (running != null)
            {
                var runningApp = apps.First(a => a.Id == info.CurrentGame);
                ActionTile(bar, "play", T("Resume {0}", running), () => StartStream(host, runningApp));
                ActionTile(bar, "stop", T("Quit {0}", running), () =>
                {
                    _toast.Show(T("Quitting {0}…", running));
                    Background(async () =>
                    {
                        string error = null;
                        try { using var http = NewHttp(host); await http.CancelAsync(); }
                        catch (Exception e) { Log.Warn("quit: " + e.Message); error = e.Message; }
                        // Apollo/Vibepollo refuse it without the launch permission, and say how to fix it.
                        Post(() => { ShowApps(host); if (error != null) _toast.Show(T("Could not quit: {0}", error), 8000); });
                    });
                });
            }
            ActionTile(bar, "settings", $"{c.Height}p{c.Fps} · {c.BitrateKbps / 1000} Mbps", () => ShowSettings(() => ShowAppList(host, info, apps, 0, running != null ? 2 : 0)));
            ActionTile(bar, "star", T("Organize apps"), () => ShowOrganizeApps(host, info, apps));
            ActionTile(bar, "trash", T("Forget this PC"), () => ForgetHost(host));

            const int perRow = 7, tw = 210, th = 280;
            TileRow row = null;
            int index = 0;
            var posters = new List<(AppEntry app, ImageView image, TextLabel initial)>();
            foreach (var a in shown)
            {
                if (index % perRow == 0) row = _grid.AddRow(index == 0 ? T("Apps") : null, 400 + (index / perRow) * (th + 44), tw, th, 32);
                var app = a;
                var tile = new View();
                var initial = Kit.Label(0, 30, tw, 150, app.Title.Length > 0 ? app.Title.Substring(0, 1).ToUpperInvariant() : "?", 96, Theme.Faint, true, HorizontalAlignment.Center);
                initial.Ellipsis = false;   // 96 px in a 120 px box came out as "…"
                tile.Add(initial);
                var image = new ImageView { Position2D = new Position2D(0, 0), Size2D = new Size2D(tw, th) };
                Compat.SetCornerRadius(image, 18f);
                image.Hide();
                tile.Add(image);
                var band = Kit.Box(8, th - 70, tw - 16, 62, new Color(0f, 0f, 0f, 0.66f), 14);
                band.Add(Kit.Label(10, 0, tw - 36, 62, app.Title, 22, Theme.Text, true, HorizontalAlignment.Center));
                tile.Add(band);
                if (app.Id == info.CurrentGame) tile.Add(Kit.Pill(10, 10, T("Running"), Theme.Green, 20));
                if (host.Favorites.Contains(app.Key)) tile.Add(Kit.Icon("star", tw - 52, 12, 40, new Color(1f, 0.8f, 0.25f, 1f)));
                if (host.Hidden.Contains(app.Key)) tile.Opacity = 0.45f;
                _grid.Add(row, tile, () => StartStream(host, app));
                posters.Add((app, image, initial));
                index++;
            }
            if (shown.Count == 0)
                _grid.Root.Add(Kit.Label(Theme.Margin, 420, 1680, 60, apps.Count == 0 ? T("This PC has no apps to stream yet.") : T("All of this PC's apps are hidden (Organize apps)."), 30, Theme.Dim));

            _grid.Layout();
            if (focusCol < 0) focusCol = Math.Max(0, shown.FindIndex(a => a.Id == info.CurrentGame));
            if (focusRow == 1 && shown.Count > 0) _grid.FocusAt(1 + focusCol / perRow, focusCol % perRow);
            else _grid.FocusAt(focusRow, Math.Max(0, focusCol));
            LoadBoxArt(host, posters, generation);
        }

        bool _showHiddenApps;

        /// <summary>
        /// Favorites and hidden apps of a PC (moonlight-tv's Star and Hide): each app goes Normal, Favorite, Hidden with
        /// left/right or OK. Saved with the PC (favorites.txt, hidden.txt).
        /// </summary>
        void ShowOrganizeApps(SavedHost host, ServerInfo info, List<AppEntry> apps)
        {
            _screen = "organize";
            ShowLayer(grid: false);
            _hints.Set(("▲▼", T("Choose")), ("◀▶", T("Change")), ("BACK", T("Done")));
            string State(AppEntry a) => host.Favorites.Contains(a.Key) ? T("Favorite") : host.Hidden.Contains(a.Key) ? T("Hidden") : T("Normal");
            void Cycle(AppEntry a, int d)
            {
                int state = host.Favorites.Contains(a.Key) ? 1 : host.Hidden.Contains(a.Key) ? 2 : 0;
                state = (state + d + 3) % 3;
                host.Favorites.Remove(a.Key);
                host.Hidden.Remove(a.Key);
                if (state == 1) host.Favorites.Add(a.Key);
                else if (state == 2) host.Hidden.Add(a.Key);
                try { _store.Save(host); } catch (Exception e) { Log.Warn("organize apps: " + e.Message); }
            }
            var showHidden = new MenuItem(T("Show hidden apps"))
            {
                Value = () => _showHiddenApps ? T("On") : T("Off"), Change = d => _showHiddenApps = !_showHiddenApps,
                Help = T("Hidden apps are left out of the list; with this on they show, dimmed, until the app closes."),
            };
            showHidden.Activate = () => { _showHiddenApps = !_showHiddenApps; _menu.Redraw(); };
            var items = new List<MenuItem> { showHidden, MenuItem.Section(T("Apps on {0}", host.Name ?? host.Address)) };
            foreach (var a in apps)
            {
                var app = a;
                var item = new MenuItem(app.Title)
                {
                    Value = () => State(app), Change = d => Cycle(app, d),
                    Help = T("Favorite: first in the list, with a star. Hidden: left out of the list (Show hidden apps brings them back). The app on the PC does not change."),
                };
                item.Activate = () => { Cycle(app, 1); _menu.Redraw(); };
                items.Add(item);
            }
            Action done = () => ShowAppList(host, info, apps, 0, 0);
            items.Add(new MenuItem(T("Done"), done));
            _menu.Show(T("Organize apps"), T("Favorites first, hidden apps out of the way."), items, done, 0, icon: "star");
        }

        /// <summary>Box art from the host, cached in data/boxart; tiles show the title's initial until it arrives.</summary>
        void LoadBoxArt(SavedHost host, List<(AppEntry app, ImageView image, TextLabel initial)> posters, int generation)
        {
            string folder = Path.Combine(_data, "boxart", (host.Address + "_" + host.HttpPort).Replace(':', '_'));
            Directory.CreateDirectory(folder);
            var missing = new List<(AppEntry, ImageView, TextLabel)>();
            foreach (var p in posters)
            {
                string file = Path.Combine(folder, ArtName(p.app));
                if (File.Exists(file) && new FileInfo(file).Length > 0) SetPoster(p.image, p.initial, file);
                if (!File.Exists(file) || File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddDays(-7)) missing.Add(p);
            }
            if (missing.Count == 0) return;
            Background(async () =>
            {
                using var http = NewHttp(host);
                try { await http.GetServerInfoAsync(); } catch { return; }   // learns the HTTPS port
                foreach (var (app, image, initial) in missing)
                {
                    if (generation != _gridGeneration) return;
                    byte[] art;
                    try { art = await http.GetBoxArtAsync(app.Id); }
                    catch (Exception e) { Log.Info($"box art {app.Title}: {e.GetType().Name}"); continue; }
                    if (art == null) continue;
                    string file = Path.Combine(folder, ArtName(app));
                    File.WriteAllBytes(file, art);
                    Post(() => { if (generation == _gridGeneration) SetPoster(image, initial, file); });
                }
            });
        }

        /// <summary>The box art's file: by UUID on Apollo/Vibepollo (their ids may change), by id on Sunshine.</summary>
        static string ArtName(AppEntry app) => new string(app.Key.Select(c => char.IsLetterOrDigit(c) || c == '-' ? c : '_').ToArray()) + ".png";

        static void SetPoster(ImageView image, TextLabel initial, string file)
        {
            image.ResourceUrl = file;
            image.Show();
            initial.Hide();
        }

        void ShowMessage(string title, string text, Action back, string icon = null)
        {
            _screen = "message";
            ShowLayer(grid: false);
            _hints.Set(("OK", T("OK")), ("BACK", T("Back")));
            _menu.Show(title, text, new List<MenuItem> { new MenuItem(T("OK"), back) }, back, 0, infoLines: 6, icon: icon);
        }

        // ---------------------------------------------------------------- settings

        List<MenuItem> SettingsItems(bool forStream)
        {
            var s = _settings;
            MenuItem Toggle(string label, Func<bool> get, Action<bool> set, string help, string on = null, string off = null)
            {
                var item = new MenuItem(label) { Value = () => get() ? (on ?? T("On")) : (off ?? T("Off")), Change = d => set(!get()), Help = help };
                item.Activate = () => { set(!get()); _menu.Redraw(); };
                return item;
            }
            MenuItem Choice(string label, Func<string> value, Action<int> change, string help)
            {
                var item = new MenuItem(label) { Value = value, Change = change, Help = help };
                item.Activate = () => { change(1); _menu.Redraw(); };
                return item;
            }
            var lead = Choice(T("Video buffer"), () => s.LowLatency ? T("not used") : s.TargetLeadMs + " ms",
                d => { if (!s.LowLatency) s.TargetLeadMs = Settings.Step(Settings.Leads, s.TargetLeadMs, d); },
                T("Only without low latency mode: how far ahead of the player's clock each frame is handed over. Lower is less delay; raise it if the picture stutters."));
            var language = Choice(T("Language"),
                () => s.Language.Length == 0 ? T("Automatic ({0})", I18n.NameOf(I18n.TvLanguage)) : I18n.NameOf(s.Language),
                d =>
                {
                    // The TV's language (""), then every translation, wrapping around; the screen is drawn again in it.
                    var codes = new List<string> { "" };
                    codes.AddRange(I18n.Languages.Select(l => l.code));
                    int i = Math.Max(0, codes.IndexOf(s.Language));
                    s.Language = codes[(i + d + codes.Count) % codes.Count];
                    ApplyLanguage();
                    Post(() => { if (_screen == "settings") ShowSettings(_settingsBack, T("Language")); });
                },
                T("The language of the menus: ◀▶ change it and OK shows them all. Automatic follows the TV's own language, and English is used where there is no translation. The log stays in English."));
            language.Activate = ShowLanguages;
            var items = new List<MenuItem>
            {
                MenuItem.Section(T("Video")),
                Choice(T("Resolution"), () => $"{Settings.Resolutions[s.Resolution].h}p ({Settings.Resolutions[s.Resolution].w}×{Settings.Resolutions[s.Resolution].h})",
                    d => s.Resolution = (s.Resolution + d + Settings.Resolutions.Length) % Settings.Resolutions.Length,
                    T("The picture size the PC encodes. 1080p suits most TVs and networks. 1440p and 4K need a strong PC and a wired network. " +
                      "A resumed app may keep the size it was started with; quit it on the PC to change it.")),
                Choice(T("Frame rate"), () => s.Fps + " fps", d => s.Fps = Settings.Step(s.OfferedFrameRates, s.Fps, d),
                    T("Frames per second. 60 is smooth and what most TVs show; 120 needs a 120 Hz TV and input. Less frames also means more delay per frame.")),
                Toggle(T("Unlock all frame rates"), () => s.UnlockFrameRates, s.SetUnlockFrameRates,
                    T("Experimental. Frame rate also offers 144, 165 and 240 fps. The TV's player may refuse them or drop frames, and the PC " +
                      "only sends that many with a screen that fast (or a virtual display). It does not make the TV any faster. Off, 120 is the most.")),
                Choice(T("Bitrate"), () => s.BitrateText(), d => s.BitrateKbps = Settings.Step(Settings.Bitrates, s.BitrateKbps, d),
                    T("How much data the stream uses. Higher is sharper. About 20 Mbps for 1080p60, 40-80 for 4K. Lower it if the picture breaks up over Wi-Fi. " +
                      "Auto works it out from the resolution, frame rate, codec and HDR (brightcraft's formula: 15 Mbps for 1080p60 H.264, 36 for 4K60 HEVC).")),
                Choice(T("Video codec"), () => s.Codec == VideoCodec.Hevc ? "HEVC (H.265)" : Settings.CodecName(s.Codec),
                    d => s.Codec = (VideoCodec)(((int)s.Codec + d + 3) % 3),
                    T("H.264 works with every PC and has the low-delay fix below. HEVC (H.265) and AV1 give a better picture at the same bitrate " +
                      "when the PC's GPU can encode them; AV1 needs a recent one (NVIDIA RTX 40, AMD RX 7000, Intel Arc or newer). " +
                      "If the PC cannot, the stream falls back to HEVC or H.264.")),
                Toggle("HDR", () => s.Hdr, v => s.Hdr = v,
                    T("10-bit HDR10 with HEVC or AV1 (not H.264). The PC must have HDR turned on for its screen (Windows: Settings, Display, Use HDR); " +
                      "while it is off the picture comes in 10-bit SDR. Turned off by itself when the PC's GPU has no 10-bit encoder.")),
                MenuItem.Section(T("Latency")),
                Toggle(T("Low latency mode"), () => s.LowLatency, v => s.LowLatency = v,
                    T("The TV's player shows each frame as soon as it is decoded, without buffering or waiting for a clock. Measured on a Tizen 9 TV: about 15 ms in the player instead of 60+. Recommended.")),
                Toggle(T("Player game mode"), () => s.PlayerGameMode, v => s.PlayerGameMode = v,
                    T("The cloud-gaming mode of the TV's player: a fast decoder, the TV's input-lag picture path and a low-latency sound output. " +
                      "It cannot be combined with 'Skip picture processing', which is then ignored. If the TV refuses it, the stream starts without it.")),
                Toggle(T("Skip picture processing"), () => s.SkipPictureQuality, v => s.SkipPictureQuality = v,
                    T("Asks the player to bypass the TV's picture-quality processing. Only used with 'Player game mode' off: the player refuses both together.")),
                Toggle(T("TV game mode"), () => s.TvGameMode, v => s.TvGameMode = v,
                    T("Switches the TV to its game picture mode while streaming, which turns off motion smoothing and other slow processing.")),
                lead,
                MenuItem.Section(T("Audio and overlay")),
                Toggle(T("Sound"), () => s.PlayAudioOnHost, v => s.PlayAudioOnHost = v,
                    T("Where the sound plays: on this TV (sent with the stream) or on the PC's own speakers."), T("On the PC"), T("On this TV")),
                Toggle(T("Sound output"), () => s.AudioInPlayer, v => s.AudioInPlayer = v,
                    T("Low latency: the sound goes through the video player, which in game mode has its own fast output (tens of ms less than the system mixer). " +
                      "System mixer: the TV's usual sound path, as in versions up to 0.2."), T("Low latency"), T("System mixer")),
                Choice(T("Statistics over the video"), () => T(Settings.StatsModes[s.StatsMode]),
                    d => s.StatsMode = (s.StatsMode + d + Settings.StatsModes.Length) % Settings.StatsModes.Length,
                    T("Compact: the frame rate and the latency from the PC to the screen, in a corner. Detailed: also the bitrate, lost frames, " +
                      "each part of the latency (the PC, the network, the TV) and the player. Ctrl+Alt+Shift+S on a keyboard changes it while streaming.")),
                Toggle(T("Summary after the stream"), () => s.StreamSummary, v => s.StreamSummary = v,
                    T("When a stream ends, one line with how long it lasted, its frame rate, the frames lost, the round trip and the player's delay (as Artemis shows it).")),
                MenuItem.Section(T("Only on some PCs (off by default)")),
                Toggle(T("Live bitrate (Vibepollo)"), () => s.LiveBitrate, v => s.LiveBitrate = v,
                    T("For a PC with Vibepollo, which changes the bitrate without restarting the stream: the stream menu shows \"Bitrate now\". " +
                      "When on, the app asks the PC whether it can at the start of each stream; other hosts just say no.")),
                Toggle(T("Adaptive bitrate (Vibepollo)"), () => s.AdaptiveBitrate, v => s.AdaptiveBitrate = v,
                    T("For a PC with Vibepollo: the bitrate goes down by itself while frames are lost (to 70 % each time) and back up when the " +
                      "network recovers, never above the Bitrate chosen. Other PCs keep it fixed.")),
                Choice(T("Virtual display (Apollo, Vibepollo)"), () => T(Settings.VirtualDisplays[s.VirtualDisplay]),
                    d => s.VirtualDisplay = (s.VirtualDisplay + d + Settings.VirtualDisplays.Length) % Settings.VirtualDisplays.Length,
                    T("For a PC with Vibepollo or Apollo. Always: the PC makes a screen of its own for the stream, with its size and refresh rate (as Artemis asks for it). " +
                      "Never: it streams its real screen. Off: nothing is asked and the PC's own setting decides.")),
                Choice(T("Render scale (Apollo, Vibepollo)"), () => s.ScaleFactor == 100 ? T("Off (100 %)") : s.ScaleFactor + " %", d => s.ScaleFactor = Settings.Step(Settings.ScaleFactors, s.ScaleFactor, d),
                    T("With the virtual display of Vibepollo or Apollo: the PC draws at this share of the stream's size and scales it to the stream (Artemis' resolution scale factor). " +
                      "Above 100 % the picture is sharper and the PC works harder; below, the PC works less.")),
                Toggle(T("Continuous audio (Vibepollo, OpenStreamMS)"), () => s.ContinuousAudio, v => s.ContinuousAudio = v,
                    T("For a PC with Vibepollo or the OpenStreamMS Sunshine (Apollo and Sunshine ignore it): it sends silence instead of leaving gaps, so the TV's sound output never stops and starts. " +
                      "Versions up to 0.7.0 always asked for it.")),
                MenuItem.Section(T("Gamepads and mouse")),
                Toggle(T("Hold Start for mouse"), () => s.PadMouseToggle, v => { s.PadMouseToggle = v; _router.StartTogglesMouse = v; },
                    T("Holding Start on a gamepad for a moment (¾ s), then letting go, switches it between controller and mouse, as in Moonlight. Turn it off if a game needs Start held.")),
                Choice(T("Scroll with a stick"), () => T(Settings.ScrollSticks[s.ScrollStick]),
                    d => { s.ScrollStick = (s.ScrollStick + d + Settings.ScrollSticks.Length) % Settings.ScrollSticks.Length; ApplyInputSettings(); },
                    T("In mouse mode, one stick scrolls (as in Artemis) and the other one moves the pointer. Off: either stick moves it, the one pushed further, as in Moonlight; the D-pad scrolls either way.")),
                Toggle(T("Remember mouse mode"), () => s.RememberMouseMode, v => { s.RememberMouseMode = v; s.MouseModeOn = v && _router.MouseMode; },
                    T("On: the gamepads stay a mouse from one stream to the next, also after closing the app, until switched back (as in Artemis). Off: every stream starts with them as controllers.")),
                Choice(T("Stick dead zone"), () => s.StickDeadzonePct == 0 ? T("Off") : s.StickDeadzonePct + " %",
                    d => { s.StickDeadzonePct = Settings.Step(Settings.Deadzones, s.StickDeadzonePct, d); ApplyInputSettings(); },
                    T("For sticks that drift: smaller movements are ignored, and past the dead zone the stick still reaches its full range. Games usually have their own; moonlight-tv uses 7 %.")),
                Toggle(T("Rumble"), () => s.Rumble, v => s.Rumble = v,
                    T("Gamepads that can vibrate do so when the game asks for it.")),
                Toggle(T("Swap A and B"), () => s.FlipAB, v => { s.FlipAB = v; ApplyInputSettings(); },
                    T("For gamepads laid out like Nintendo's: the button marked A reaches the PC as B, and B as A.")),
                Toggle(T("Swap X and Y"), () => s.FlipXY, v => { s.FlipXY = v; ApplyInputSettings(); },
                    T("For gamepads laid out like Nintendo's: the button marked X reaches the PC as Y, and Y as X.")),
                Toggle(T("Mouse for games"), () => s.MouseRelative, v => s.MouseRelative = v, MouseHelp),
                Toggle(T("Swap mouse buttons"), () => s.SwapMouseButtons, v => s.SwapMouseButtons = v,
                    T("The left and right buttons of a mouse on the TV are swapped, for left-handed use.")),
                Toggle(T("Reverse the mouse wheel"), () => s.ReverseScroll, v => s.ReverseScroll = v,
                    T("A mouse wheel on the TV scrolls the other way (moonlight-qt's reverse scrolling).")),
                Toggle(T("View only"), () => s.ViewOnly, v => s.ViewOnly = v,
                    T("Nothing you press (gamepads, keyboard, mouse) reaches the PC: for watching someone play there (moonlight-tv's view-only mode). BACK and the menu combination still work.")),
                MenuItem.Section(T("Advanced")),
                Toggle(T("H.264: decode without reordering"), () => s.PatchSps, v => s.PatchSps = v,
                    T("Adds max_num_reorder_frames = 0 to the stream when the PC's encoder leaves it out, so the decoder does not hold frames back.")),
                Toggle(T("Decoder headroom"), () => s.DecoderHeadroom, v => s.DecoderHeadroom = v,
                    T("Sets the decoder up for at least 1080p, so the picture still shows when the PC sends a bigger size than asked (for example a resumed app).")),
                Toggle(T("Recover without a keyframe"), () => s.RecoverWithoutIdr, v => s.RecoverWithoutIdr = v,
                    T("When the network loses a frame, the PC is asked to leave it out of its next frame instead of sending a whole keyframe " +
                      "(reference frame invalidation, as in Moonlight). The picture comes back sooner, above all over Wi-Fi, where the big burst of a keyframe is often lost again. " +
                      "Only with PCs that offer it (Sunshine with an NVIDIA GPU); with the others a lost frame waits for a keyframe. Turn it off if the picture breaks up after a frame is lost.")),
                Toggle(T("Reconnect by itself"), () => s.AutoReconnect, v => s.AutoReconnect = v,
                    T("When the connection drops (Wi-Fi, the PC busy for a moment), the stream starts again on its own a few times before giving up.")),
                Toggle(T("Connection warnings"), () => s.ConnectionWarnings, v => s.ConnectionWarnings = v,
                    T("A notice at the bottom of the picture while the network loses frames (Moonlight's \"slow connection\"), as a hint to lower the bitrate.")),
                Toggle(T("Keep the TV on"), () => s.KeepAwake, v => s.KeepAwake = v,
                    T("The TV's screen stays on while streaming, even after hours without a remote key (only a gamepad or a mouse in use), as moonlight-qt and moonlight-tv do.")),
                MenuItem.Section(T("PCs and apps")),
                Toggle(T("Close the app on the PC"), () => s.QuitAppAfter, v => s.QuitAppAfter = v,
                    T("Disconnecting also quits the game or app on the PC, so it does not keep running there.")),
                Toggle(T("Optimize game settings"), () => s.OptimizeGameSettings, v => s.OptimizeGameSettings = v,
                    T("Lets the PC change its own resolution to the stream's (Sunshine does it when its display device settings are set up) and some games' settings.")),
                Choice(T("App order"), () => T(Settings.AppOrders[s.AppOrder]), d => s.AppOrder = (s.AppOrder + d + Settings.AppOrders.Length) % Settings.AppOrders.Length,
                    T("The order of a PC's apps: as the PC lists them, or by name. Favorites (Organize apps, in a PC's app list) come first either way.")),
                new MenuItem(T("Forget all PCs"), () => ConfirmForgetAll(() => ShowSettings(_settingsBack))) { Icon = "trash", Help = T("Removes every paired PC from this TV; each one has to be paired again.") },
                MenuItem.Section(T("Interface")),
                language,
                new MenuItem(T("Controls"), () => ShowControls(() => ShowSettings(_settingsBack), false)) { Help = T("What each button of the remote, a gamepad, a keyboard and a mouse does.") },
                new MenuItem(T("Version"), () => { })
                {
                    Value = VersionValue,
                    Help = T("New versions are at {0}. Install them with Apps2Samsung, as this one.", ReleasesPage),
                },
                Toggle(T("Check for new versions"), () => s.CheckUpdates, v => s.CheckUpdates = v,
                    T("Once a day, a few seconds after the app opens, it reads the list of releases on GitHub and says when a newer Vibelight is out. Nothing about you or your PCs is sent.")),
                new MenuItem(T("Restore the defaults"), () =>
                {
                    string before = s.Language;
                    s.CopyFrom(Settings.Defaults());
                    ApplyInputSettings();
                    if (s.Language != before)
                    {
                        ApplyLanguage();
                        Post(() => { if (_screen == "settings") ShowSettings(_settingsBack, T("Restore the defaults")); });
                    }
                    else _menu.Redraw();
                    _toast.Show(T("Default settings restored"));
                }) { Help = T("Puts every setting back to how the app came.") },
            };
            return items;
        }

        Action _settingsBack;

        /// <summary>The settings screen; focus: the label of the row to select (after the language changed).</summary>
        void ShowSettings(Action back, string focus = null)
        {
            _settingsBack = back;
            _screen = "settings";
            ShowLayer(grid: false);
            _hints.Set(("▲▼", T("Choose")), ("◀▶", T("Change")), ("BACK", T("Save and return")));
            Action done = () => { _settings.Save(); back(); };
            var items = SettingsItems(false);
            int selected = focus == null ? 1 : Math.Max(1, items.FindIndex(i => !i.Header && i.Label == focus));
            _menu.Show(T("Settings"), null, items, done, selected, icon: "settings");
        }

        /// <summary>
        /// Every language in a list, each written in its own name (so it can be found from a language one cannot read),
        /// the one in use marked; OK uses it and goes back to the settings, drawn in it.
        /// </summary>
        void ShowLanguages()
        {
            _screen = "settings";
            ShowLayer(grid: false);
            _hints.Set(("▲▼", T("Choose")), ("OK", T("Select")), ("BACK", T("Back")));
            var s = _settings;
            var codes = new List<string> { "" };
            codes.AddRange(I18n.Languages.Select(l => l.code));
            Action back = () => ShowSettings(_settingsBack, T("Language"));
            var items = codes.Select(code => new MenuItem(
                code.Length == 0 ? T("Automatic ({0})", I18n.NameOf(I18n.TvLanguage)) : I18n.NameOf(code), () =>
                {
                    s.Language = code;
                    ApplyLanguage();
                    back();
                })
            { Value = () => code == s.Language ? T("In use") : "" }).ToList();
            _menu.Show(T("Language"),
                T("Each language is written in its own name. Automatic follows the TV's language; texts without a translation show in English."),
                items, back, Math.Max(0, codes.IndexOf(s.Language)), infoLines: 2, icon: "settings");
        }

        // ---------------------------------------------------------------- controls

        /// <summary>What each control does (brightcraft's navigation guide).</summary>
        void ShowControls(Action back, bool side)
        {
            if (!side) { _screen = "settings"; ShowLayer(grid: false); }
            _hints.Set(("▲▼", T("Choose")), ("BACK", T("Back")));
            MenuItem Row(string control, string action, string help = null) => new MenuItem(control) { Value = () => action, Help = help };
            var items = new List<MenuItem>
            {
                MenuItem.Section(T("Remote")),
                Row(T("Arrows and OK"), T("Move and choose")),
                Row("BACK", T("Back · stream menu"), T("In the menus it goes back. While streaming it opens the stream menu; on the PC list, twice exits.")),
                MenuItem.Section(T("Gamepad")),
                Row("Start+Back+LB+RB", T("Stream menu")),
                Row(T("Hold Start ¾ s"), T("Controller / mouse"), T("Let go after a moment. In mouse mode either stick moves the pointer, A/B/X click left/right/middle, " +
                    "LB/RB go back/forward, the D-pad scrolls, Back is Escape and Y opens the keyboard.")),
                MenuItem.Section(T("Keyboard (Ctrl+Alt+Shift and…)")),
                Row("Q", T("End the stream")),
                Row("S", T("Statistics")),
                Row("Z", T("Let go of the mouse")),
                Row("M", T("Mouse: games / desktop")),
                MenuItem.Section(T("Mouse")),
                Row(T("Games"), T("Held, sends movement"), MouseHelp),
                Row(T("Desktop"), T("Sends the position"), MouseHelp),
                new MenuItem(T("Back"), back),
            };
            _menu.Show(T("Controls"), side ? null : T("From the stream menu too (BACK while streaming)."), items, back, 1, infoLines: 1, icon: side ? null : "gamepad", side: side);
        }

        // ---------------------------------------------------------------- input test

        void ShowInputTest()
        {
            _screen = "input";
            ShowLayer(grid: false);
            _hints.Set(("BACK", T("Back (B on a gamepad)")));
            _inputLog.Clear();
            _menu.Show(T("Input test"), InputTestText(), new List<MenuItem> { new MenuItem(T("Back"), () => ShowHosts(1, 2)) },
                () => ShowHosts(1, 2), 0, infoLines: 18, icon: "gamepad");
        }

        string InputTestText() =>
            T("Press keys on the remote, a keyboard or a gamepad.") + "\n\n" + T("Gamepads (evdev): {0}", _router.Describe(true)) + "\n" + _pads.Diagnostics +
            "\n\n" + T("Last events:") + "\n" + string.Join("\n", _inputLog);

        void InputEvent(string line)
        {
            Log.Info("input: " + line);
            _inputLog.AddFirst(line);
            while (_inputLog.Count > 8) _inputLog.RemoveLast();
            if (_screen == "input") _menu.SetInfo(InputTestText());
        }

        // ---------------------------------------------------------------- log

        /// <summary>The last log lines; skip counts lines back from the newest.</summary>
        void ShowLog(int skip, int selected = 0)
        {
            _screen = "log";
            ShowLayer(grid: false);
            _hints.Set(("▲▼", T("Choose")), ("OK", T("Select")), ("BACK", T("Back")));
            const int Lines = 12;
            string text;
            int total;
            lock (_logLock)
            {
                total = _recentLog.Count;
                skip = Math.Max(0, Math.Min(skip, Math.Max(0, total - Lines)));
                int start = Math.Max(0, total - skip - Lines);
                text = string.Join("\n", _recentLog.GetRange(start, Math.Min(Lines, total - start)));
            }
            var items = new List<MenuItem>
            {
                new MenuItem(T("Older"), () => ShowLog(skip + Lines, 0)),
                new MenuItem(T("Newer"), () => ShowLog(skip - Lines, 1)),
                new MenuItem(T("Back"), () => ShowHosts(1, 3)),
            };
            _menu.Show(T("Log ({0} of {1})", total - skip, total), text, items, () => ShowHosts(1, 3), selected, infoLines: 12, icon: "log");
        }
    }
}
