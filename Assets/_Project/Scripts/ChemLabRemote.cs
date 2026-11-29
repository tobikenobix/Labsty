using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace ChemLab
{
    /// <summary>
    /// Phone setup: a tiny web server on the headset, so a supervisor can set up the next run from a phone browser on
    /// the same Wi-Fi (or the phone's hotspot). It serves Resources/ChemLab/remote.html at http://headset-ip:8080 and a
    /// JSON API behind a 4-digit PIN that the lobby's "Choose hazards" plate shows. The phone sets which hazards are on,
    /// how many per run, the time limit and pass marks, and the testing aids (developer mode, placement seed).
    /// Changes are refused while a run is in progress and apply to the next run.
    ///
    /// Threads: the listener and the requests run on background threads and never touch Unity objects. They read a
    /// state snapshot the main thread publishes, and hand settings changes to the main thread through a queue.
    /// </summary>
    public class ChemLabRemote : MonoBehaviour
    {
        public const int Port = 8080;
        const int MaxWrongPins = 5;
        const float LockSeconds = 30f, WaitForMainThread = 2f;

        /// <summary>"http://192.168.1.23:8080", or null while the headset has no network address.</summary>
        public static string Address { get; private set; }
        /// <summary>The 4-digit PIN for this app start.</summary>
        public static string Pin { get; private set; }
        /// <summary>False when the port could not be opened.</summary>
        public static bool Running { get; private set; }
        /// <summary>Fired on the main thread when Address or Running changes (the lobby repaints its phone line).</summary>
        public static event Action AddressChanged;

        static ChemLabRemote instance;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Create()
        {
            if (Application.isBatchMode || instance != null) return;
            var go = new GameObject("ChemLabRemote");
            DontDestroyOnLoad(go);
            go.AddComponent<ChemLabRemote>();
        }

        // ---------- JSON shapes (remote.html sends and reads these) ----------

        [Serializable]
        class HazardDto
        {
            public string id, title;
            public bool critical, on;
        }

        [Serializable]
        class StateDto
        {
            public string scene;
            public bool runInProgress;
            public int queued;   // changes waiting for the main thread (headset asleep)
            public HazardDto[] hazards;
            public int hazardsPerRun;
            public int timeLimitSeconds, passScore, minDetected, minCorrect;   // in effect for the next run
            public int defaultTimeLimitSeconds, defaultPassScore, defaultMinDetected, defaultMinCorrect;   // hazards.json
            public bool developerMode, randomizePlacement;
            public int placementSeed;   // -1 = new random placement each run
            public StateDto WithQueued(int n) { var s = (StateDto)MemberwiseClone(); s.queued = n; return s; }
        }

#pragma warning disable 0649   // filled by JsonUtility from the phone's POST
        [Serializable]
        class SettingsDto
        {
            public string[] disabledHazards;
            public int hazardsPerRun;
            public int timeLimitSeconds, passScore, minDetected, minCorrect;
            public bool developerMode, randomizePlacement;
            public int placementSeed;
        }
#pragma warning restore 0649

        class Change
        {
            public SettingsDto settings;
            public readonly ManualResetEventSlim applied = new ManualResetEventSlim(false);
        }

        // ---------- shared between threads ----------

        TcpListener listener;
        Thread acceptThread;
        volatile bool stopping;
        volatile StateDto state;
        volatile string addressFound;   // written by the address probe, published by Update
        volatile bool probing;
        byte[] page;
        string[] hazardIds;   // fixed after Start; read by the request threads for validation
        int maxMin;           // the hazard count, the top of minDetected / minCorrect
        readonly ConcurrentQueue<Change> changes = new ConcurrentQueue<Change>();
        readonly object pinLock = new object();
        int wrongPins;
        DateTime lockedUntil = DateTime.MinValue;

        // ---------- main thread ----------

        LabConfig defaults;
        float nextState, nextProbe;
        bool lastRunning;

        void Awake()
        {
            if (instance != null) { Destroy(gameObject); return; }
            instance = this;
            Pin = new System.Random(Guid.NewGuid().GetHashCode()).Next(1000, 10000).ToString();
            defaults = LabConfig.LoadDefaults();
            hazardIds = defaults.hazards.Select(h => h.id).ToArray();
            maxMin = Mathf.Max(1, hazardIds.Length);
            var html = Resources.Load<TextAsset>("ChemLab/remote");
            page = html != null ? html.bytes : Encoding.UTF8.GetBytes("<h1>Resources/ChemLab/remote.html is missing</h1>");
            PublishState();
            StartServer();
            SceneManager.sceneLoaded += OnSceneLoaded;
        }

        void OnDestroy()
        {
            SceneManager.sceneLoaded -= OnSceneLoaded;
            if (instance != this) return;
            StopServer();
            instance = null;
            Running = false;
            Address = null;
        }

        void OnApplicationQuit() => StopServer();

        void OnSceneLoaded(Scene s, LoadSceneMode m) => PublishState();

        void Update()
        {
            ApplyChanges();
            if (Time.unscaledTime >= nextState) PublishState();   // also catches changes made on the lobby plates
            if (Time.unscaledTime >= nextProbe && !probing)
            {
                nextProbe = Time.unscaledTime + 5f;   // Wi-Fi can come and go while the app runs
                probing = true;
                ThreadPool.QueueUserWorkItem(_ => { addressFound = FindAddress(); probing = false; });
            }
            string addr = Running && addressFound != null ? $"http://{addressFound}:{Port}" : null;
            if (addr != Address || Running != lastRunning)
            {
                Address = addr;
                lastRunning = Running;
                if (addr != null) Debug.Log($"[ChemLab] Phone setup: {addr} PIN {Pin}");
                AddressChanged?.Invoke();
            }
        }

        static bool InRun => SceneManager.GetActiveScene().name == ChemLabRun.LabScene;

        void PublishState()
        {
            nextState = Time.unscaledTime + 1f;
            var sc = defaults.scoring;
            int Or(int v, int d) => v >= 0 ? v : d;
            state = new StateDto
            {
                scene = SceneManager.GetActiveScene().name,
                runInProgress = InRun,
                hazards = defaults.hazards.Select(h => new HazardDto
                {
                    id = h.id, title = h.title, critical = h.mandatoryCritical, on = !ChemLabRun.DisabledHazards.Contains(h.id),
                }).ToArray(),
                hazardsPerRun = ChemLabRun.HazardsPerRun,
                timeLimitSeconds = ChemLabRun.TimeLimitSeconds > 0 ? ChemLabRun.TimeLimitSeconds : Mathf.RoundToInt(defaults.timeLimitSeconds),
                passScore = Or(ChemLabRun.PassScore, sc.passScore),
                minDetected = Or(ChemLabRun.MinDetected, sc.minDetected),
                minCorrect = Or(ChemLabRun.MinCorrect, sc.minCorrect),
                defaultTimeLimitSeconds = Mathf.RoundToInt(defaults.timeLimitSeconds),
                defaultPassScore = sc.passScore,
                defaultMinDetected = sc.minDetected,
                defaultMinCorrect = sc.minCorrect,
                developerMode = ChemLabRun.DeveloperMode,
                randomizePlacement = ChemLabRun.RandomizePlacement,
                placementSeed = ChemLabRun.PlacementSeed,
            };
        }

        /// <summary>Applies the changes the phone sent, oldest first. During a run they wait for the run to end.</summary>
        void ApplyChanges()
        {
            bool any = false;
            while (!InRun && changes.TryDequeue(out var c))
            {
                var s = c.settings;
                var sc = defaults.scoring;
                ChemLabRun.DisabledHazards.Clear();
                foreach (var id in s.disabledHazards) ChemLabRun.DisabledHazards.Add(id);
                ChemLabRun.HazardsPerRun = s.hazardsPerRun;
                // a value equal to hazards.json is stored as "use hazards.json", so a later edit of the file still counts
                ChemLabRun.TimeLimitSeconds = s.timeLimitSeconds == Mathf.RoundToInt(defaults.timeLimitSeconds) ? -1 : s.timeLimitSeconds;
                ChemLabRun.PassScore = s.passScore == sc.passScore ? -1 : s.passScore;
                ChemLabRun.MinDetected = s.minDetected == sc.minDetected ? -1 : s.minDetected;
                ChemLabRun.MinCorrect = s.minCorrect == sc.minCorrect ? -1 : s.minCorrect;
                ChemLabRun.DeveloperMode = s.developerMode;
                ChemLabRun.RandomizePlacement = s.randomizePlacement;
                ChemLabRun.PlacementSeed = s.placementSeed;
                ChemLabRun.SaveHazardSettings();
                c.applied.Set();
                any = true;
                Debug.Log($"[ChemLab] Phone setup applied: {s.hazardsPerRun} per run, off [{string.Join(",", s.disabledHazards)}], " +
                          $"{s.timeLimitSeconds} s, pass {s.passScore}, min {s.minDetected}/{s.minCorrect}, dev {s.developerMode}, seed {s.placementSeed}");
            }
            if (!any) return;
            PublishState();
            ChemLabRun.NotifySettingsChanged();
        }

        // ---------- server ----------

        void StartServer()
        {
            try
            {
                listener = new TcpListener(IPAddress.Any, Port);
                listener.Start();
                Running = true;
                acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "ChemLabRemote" };
                acceptThread.Start();
            }
            catch (Exception e)
            {
                Running = false;
                Debug.LogWarning($"[ChemLab] Phone setup is off: could not open port {Port} ({e.Message}).");
            }
        }

        void StopServer()
        {
            stopping = true;
            try { listener?.Stop(); } catch { /* already closed */ }
            listener = null;
        }

        void AcceptLoop()
        {
            while (!stopping)
            {
                TcpClient client;
                try { client = listener.AcceptTcpClient(); }
                catch { if (stopping) return; continue; }
                ThreadPool.QueueUserWorkItem(_ => Serve(client));
            }
        }

        void Serve(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = client.SendTimeout = 5000;
                    var stream = client.GetStream();
                    if (!ReadRequest(stream, out var method, out var path, out var headers, out var body)) return;
                    Respond(stream, Handle(method, path, headers, body));
                }
                catch (Exception e)
                {
                    if (!stopping) Debug.LogWarning("[ChemLab] Phone setup request failed: " + e.Message);
                }
            }
        }

        struct Reply
        {
            public int code;
            public string type;
            public byte[] body;
            public static Reply Json(int code, string json) => new Reply { code = code, type = "application/json; charset=utf-8", body = Encoding.UTF8.GetBytes(json) };
            public static Reply Message(int code, string msg) => Json(code, "{\"message\":\"" + msg.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"}");
        }

        Reply Handle(string method, string path, Dictionary<string, string> headers, string body)
        {
            int q = path.IndexOf('?');
            if (q >= 0) path = path.Substring(0, q);
            if (method == "GET" && (path == "/" || path == "/index.html"))
                return new Reply { code = 200, type = "text/html; charset=utf-8", body = page };
            if (!path.StartsWith("/api/")) return Reply.Message(404, "Not found");

            string pinError = CheckPin(headers.TryGetValue("x-pin", out var p) ? p : null);
            if (pinError != null) return Reply.Message(403, pinError);

            if (method == "GET" && path == "/api/state")
                return Reply.Json(200, JsonUtility.ToJson(state.WithQueued(changes.Count)));   // JsonUtility is safe off the main thread

            if (method == "POST" && path == "/api/settings")
            {
                SettingsDto s;
                try { s = JsonUtility.FromJson<SettingsDto>(body); }
                catch { return Reply.Message(400, "The settings could not be read."); }
                string error = Validate(s);
                if (error != null) return Reply.Message(400, error);
                if (state.runInProgress) return Reply.Message(409, "A run is in progress. Change the setup after it ends.");
                var c = new Change { settings = s };
                changes.Enqueue(c);
                return c.applied.Wait(TimeSpan.FromSeconds(WaitForMainThread))
                    ? Reply.Message(200, "Saved. It applies to the next run.")
                    : Reply.Message(202, "Saved. The headset seems to be asleep: it applies as soon as it wakes.");
            }
            return Reply.Message(404, "Not found");
        }

        /// <summary>Null when the PIN is right. Five wrong PINs lock the API for 30 seconds.</summary>
        string CheckPin(string given)
        {
            lock (pinLock)
            {
                if (DateTime.UtcNow < lockedUntil) return "Too many wrong PINs. Wait 30 seconds and try again.";
                if (given == Pin) { wrongPins = 0; return null; }
                if (++wrongPins >= MaxWrongPins)
                {
                    wrongPins = 0;
                    lockedUntil = DateTime.UtcNow.AddSeconds(LockSeconds);
                    return "Too many wrong PINs. Wait 30 seconds and try again.";
                }
                return "Wrong PIN. It is shown on the headset, on the lobby's Choose hazards plate.";
            }
        }

        /// <summary>Null when the settings are usable (pure data checks, safe on any thread).</summary>
        string Validate(SettingsDto s)
        {
            if (s == null) return "No settings were sent.";
            if (s.disabledHazards == null) s.disabledHazards = new string[0];
            var unknown = s.disabledHazards.FirstOrDefault(id => !hazardIds.Contains(id));
            if (unknown != null) return $"Unknown hazard '{unknown}'.";
            s.disabledHazards = s.disabledHazards.Distinct().ToArray();
            if (hazardIds.All(id => s.disabledHazards.Contains(id))) return "At least one hazard has to stay on.";
            if (s.hazardsPerRun < 1 || s.hazardsPerRun > hazardIds.Length) return $"Hazards per run must be 1 to {hazardIds.Length}.";
            if (s.timeLimitSeconds < 120 || s.timeLimitSeconds > 1800) return "The time limit must be 2 to 30 minutes.";
            if (s.passScore < 0 || s.passScore > 100) return "The pass score must be 0 to 100.";
            if (s.minDetected < 0 || s.minDetected > maxMin) return $"Minimum found must be 0 to {maxMin}.";
            if (s.minCorrect < 0 || s.minCorrect > maxMin) return $"Minimum correct must be 0 to {maxMin}.";
            if (s.placementSeed < -1) return "The placement seed must be empty (random) or 0 or more.";
            return null;
        }

        // ---------- minimal HTTP/1.1 ----------

        const int MaxHeader = 8192, MaxBody = 16384;

        static bool ReadRequest(NetworkStream stream, out string method, out string path, out Dictionary<string, string> headers, out string body)
        {
            method = path = body = null;
            headers = new Dictionary<string, string>();
            var buf = new List<byte>(1024);
            int end = -1;
            while (end < 0)
            {
                int b = stream.ReadByte();
                if (b < 0) return false;
                buf.Add((byte)b);
                int n = buf.Count;
                if (n >= 4 && buf[n - 4] == '\r' && buf[n - 3] == '\n' && buf[n - 2] == '\r' && buf[n - 1] == '\n') end = n;
                if (n > MaxHeader) return false;
            }
            var lines = Encoding.ASCII.GetString(buf.ToArray()).Split(new[] { "\r\n" }, StringSplitOptions.None);
            var first = lines[0].Split(' ');
            if (first.Length < 2) return false;
            method = first[0].ToUpperInvariant();
            path = first[1];
            foreach (var l in lines.Skip(1))
            {
                int c = l.IndexOf(':');
                if (c > 0) headers[l.Substring(0, c).Trim().ToLowerInvariant()] = l.Substring(c + 1).Trim();
            }
            int length = headers.TryGetValue("content-length", out var cl) && int.TryParse(cl, out var v) ? v : 0;
            if (length < 0 || length > MaxBody) return false;
            var data = new byte[length];
            for (int read = 0; read < length;)
            {
                int r = stream.Read(data, read, length - read);
                if (r <= 0) return false;
                read += r;
            }
            body = Encoding.UTF8.GetString(data);
            return true;
        }

        static void Respond(NetworkStream stream, Reply r)
        {
            string reason = r.code == 200 ? "OK" : r.code == 202 ? "Accepted" : r.code == 400 ? "Bad Request" : r.code == 403 ? "Forbidden"
                : r.code == 404 ? "Not Found" : r.code == 409 ? "Conflict" : "Error";
            var head = $"HTTP/1.1 {r.code} {reason}\r\nContent-Type: {r.type}\r\nContent-Length: {r.body.Length}\r\n" +
                       "Cache-Control: no-store\r\nConnection: close\r\n\r\n";
            var h = Encoding.ASCII.GetBytes(head);
            stream.Write(h, 0, h.Length);
            stream.Write(r.body, 0, r.body.Length);
            stream.Flush();
        }

        // ---------- the headset's address ----------

        /// <summary>The IPv4 address other devices on the network reach the headset at, or null.</summary>
        static string FindAddress()
        {
            try
            {
                // "Connecting" a UDP socket sends nothing; it only picks the interface the default route uses.
                using (var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
                {
                    s.Connect("8.8.8.8", 65530);
                    if (s.LocalEndPoint is IPEndPoint ep && Usable(ep.Address)) return ep.Address.ToString();
                }
            }
            catch { /* no default route, e.g. a hotspot without internet: try the interfaces */ }
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                        if (ua.Address.AddressFamily == AddressFamily.InterNetwork && Usable(ua.Address)) return ua.Address.ToString();
                }
            }
            catch { /* some Android versions refuse to list interfaces */ }
            return null;
        }

        static bool Usable(IPAddress a) =>
            a != null && !IPAddress.IsLoopback(a) && !a.Equals(IPAddress.Any) && !a.ToString().StartsWith("169.254.");
    }
}
