// GrayBridge: exposes Poly Bridge 3 over a loopback-only HTTP API so a bridge can
// be designed and built programmatically. Placement goes through the game's own
// AllowPlacement / TryFormEdgeBetweenJoints checks, so build zones, budget, material
// limits and max edge lengths all apply exactly as they do for a mouse.
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using BepInEx;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using PhysEdge = Poly.Physics.Edge;

namespace GrayBridge
{
    [BepInPlugin(Guid, "GrayBridge", "0.2.0")]
    public class Plugin : BaseUnityPlugin
    {
        public const string Guid = "komeiji-shiki.graybridge";

        private void Awake()
        {
            Runner.Port = Config.Bind("Server", "Port", 18766, "Loopback port of the HTTP API.").Value;
            var dataDir = Config.Bind("Paths", "DataDir", "",
                "Folder for screenshots and snapshots. Empty means BepInEx/GrayBridge.").Value;
            Runner.DataDir = string.IsNullOrEmpty(dataDir) ? Path.Combine(Paths.BepInExRootPath, "GrayBridge") : dataDir;

            Application.runInBackground = true;
            var go = new GameObject("GrayBridgeRunner");
            go.hideFlags = HideFlags.HideAndDontSave;
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.AddComponent<Runner>();
            Protect.Install(Logger);
            Logger.LogInfo("GrayBridge loaded, listening on 127.0.0.1:" + Runner.Port + ", data in " + Runner.DataDir);
        }
    }

    internal class Job
    {
        public string Method;
        public string Path;
        public JObject Body = new JObject();
        public string Response;
        public int Code = 200;
        public readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);

        public void Finish(JToken t, int code = 200)
        {
            Response = t.ToString(Formatting.None);
            Code = code;
            Done.Set();
        }
    }

    internal class EdgeTrack
    {
        public string Id;
        public string Mat;
        public float Ax, Ay, Bx, By, Len;
        public float Max, TMax, Last;
        public bool Broken;
        public float TBroken;
    }

    public partial class Runner : MonoBehaviour
    {
        public static int Port = 18766;
        public static string DataDir = "";
        private static string ShotDir => Path.Combine(DataDir, "shots");
        private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

        private static readonly ConcurrentQueue<Job> Queue = new ConcurrentQueue<Job>();
        private static readonly Dictionary<string, EdgeTrack> Tracks = new Dictionary<string, EdgeTrack>();
        private static bool _wasSimulating;

        private static readonly Func<PhysEdge, float> StressNormalized =
            (Func<PhysEdge, float>)Delegate.CreateDelegate(typeof(Func<PhysEdge, float>),
                typeof(PhysEdge).GetProperty("smoothedStressNormalized", All).GetGetMethod(true));
        private static readonly Func<PhysEdge, float> StressSigned =
            (Func<PhysEdge, float>)Delegate.CreateDelegate(typeof(Func<PhysEdge, float>),
                typeof(PhysEdge).GetProperty("smoothedStressSigned", All).GetGetMethod(true));
        private static readonly FieldInfo TerrainPolys = typeof(TerrainIsland).GetField("m_PolygonShapes", All);
        private static readonly MethodInfo DoneLevelPreload = typeof(Campaign).GetMethod("DoneLevelPreload", All);
        private static readonly MethodInfo DoClear = typeof(Panel_BuildToolBar).GetMethod("DoClear", All);

        private void Start()
        {
            var t = new Thread(ServerLoop) { IsBackground = true, Name = "GrayBridgeServer" };
            t.Start();
        }

        // ---------------------------------------------------------------- transport

        private static void ServerLoop()
        {
            var listener = new TcpListener(IPAddress.Loopback, Port);
            listener.Start();
            while (true)
            {
                var client = listener.AcceptTcpClient();
                ThreadPool.QueueUserWorkItem(_ => Handle(client));
            }
        }

        private static void Handle(TcpClient client)
        {
            try
            {
                using (client)
                {
                    client.NoDelay = true;
                    var stream = client.GetStream();
                    var head = new MemoryStream();
                    int b, match = 0;
                    while (match < 4 && (b = stream.ReadByte()) != -1)
                    {
                        head.WriteByte((byte)b);
                        if (b == '\r' && (match == 0 || match == 2)) match++;
                        else if (b == '\n' && (match == 1 || match == 3)) match++;
                        else match = b == '\r' ? 1 : 0;
                    }
                    var lines = Encoding.ASCII.GetString(head.ToArray()).Split(new[] { "\r\n" }, StringSplitOptions.None);
                    var first = lines[0].Split(' ');
                    if (first.Length < 2) return;
                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 1; i < lines.Length; i++)
                    {
                        int colon = lines[i].IndexOf(':');
                        if (colon > 0) headers[lines[i].Substring(0, colon).Trim()] = lines[i].Substring(colon + 1).Trim();
                    }
                    int length = headers.TryGetValue("Content-Length", out var cl) ? int.Parse(cl) : 0;
                    if (length < 0 || length > 4 << 20)
                    {
                        Reply(client, stream, 413, new JObject { ["error"] = "body too large" });
                        return;
                    }
                    var body = new byte[length];
                    int got = 0;
                    while (got < length)
                    {
                        int n = stream.Read(body, got, length - got);
                        if (n <= 0) break;
                        got += n;
                    }
                    // Refuse only after the body is read: closing a socket with unread input makes
                    // Windows send a reset, and the client loses the error reply.
                    var refusal = Refuse(first[0], first[1].Split('?')[0], headers);
                    if (refusal != null)
                    {
                        Reply(client, stream, refusal.Item1, new JObject { ["error"] = refusal.Item2 });
                        return;
                    }
                    var job = new Job { Method = first[0], Path = first[1].Split('?')[0] };
                    if (length > 0) job.Body = JObject.Parse(Encoding.UTF8.GetString(body));
                    Queue.Enqueue(job);
                    if (!job.Done.Wait(TimeSpan.FromSeconds(150)))
                        job.Finish(new JObject { ["error"] = "timeout" }, 504);
                    Write(stream, job.Code, job.Response ?? "{}");
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[GrayBridge] connection error: " + ex.Message);
            }
        }

        // The API is meant for local scripts and agents, never for web pages. Browsers attach an
        // Origin header to every cross-site POST, a rebinding attack shows up as a foreign Host, and
        // plain GETs (img tags, links) are limited to read-only paths, so a page cannot drive the game.
        private static Tuple<int, string> Refuse(string method, string path, Dictionary<string, string> headers)
        {
            if (headers.ContainsKey("Origin"))
                return Tuple.Create(403, "requests from web pages are not accepted");
            if (headers.TryGetValue("Host", out var host))
            {
                var name = host.StartsWith("[") ? host.Substring(0, host.IndexOf(']') + 1) : host.Split(':')[0];
                if (name != "127.0.0.1" && name != "localhost" && name != "[::1]")
                    return Tuple.Create(403, "unexpected Host " + host);
            }
            if (method != "GET" && method != "POST")
                return Tuple.Create(405, "only GET and POST are supported");
            if (method == "GET" && !ReadOnlyPaths.Contains(path))
                return Tuple.Create(405, path + " changes the game, send it as POST");
            return null;
        }

        private static void Reply(TcpClient client, Stream stream, int code, JToken body)
        {
            Write(stream, code, body.ToString(Formatting.None));
            try { client.Client.Shutdown(SocketShutdown.Send); }
            catch { }
        }

        private static void Write(Stream stream, int code, string json)
        {
            var payload = Encoding.UTF8.GetBytes(json);
            var header = Encoding.ASCII.GetBytes(
                "HTTP/1.1 " + code + " " + (code == 200 ? "OK" : "Error") + "\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: " +
                payload.Length + "\r\nConnection: close\r\n\r\n");
            stream.Write(header, 0, header.Length);
            stream.Write(payload, 0, payload.Length);
        }

        private void Update()
        {
            if (!Application.runInBackground) Application.runInBackground = true;
            TickProtect();
            while (Queue.TryDequeue(out var job))
            {
                try
                {
                    var result = Route(job);
                    if (result != null) job.Finish(result);
                }
                catch (Exception ex)
                {
                    job.Finish(new JObject { ["error"] = ex.ToString() }, 500);
                }
            }
        }

        private JToken Route(Job j)
        {
            if (!ReadOnlyPaths.Contains(j.Path))
            {
                Protect.Armed = true;
                _lastApiCommand = Time.realtimeSinceStartup;
                if (j.Path == "/sim/start") BeginBotRun();
            }
            switch (j.Path)
            {
                case "/ping": return new JObject { ["ok"] = true };
                case "/status": return Status();
                case "/levels": return Levels();
                case "/level": return LevelInfo();
                case "/bridge": return BridgeInfo();
                case "/open": return Open(j);
                case "/clear": return Clear();
                case "/build": StartCoroutine(BuildRoutine(j)); return null;
                case "/sim": return SimReport(j);
                case "/sim/start": return SimStart();
                case "/sim/stop": return SimStop();
                case "/sim/speed": return SimSpeed(j);
                case "/ui/close-info": GameUI.m_Instance.m_LevelInfo.Close(); return Status();
                case "/say": return Say(j);
                case "/shot": StartCoroutine(ShotRoutine(j)); return null;
                default: return RouteExtra(j);
            }
        }

        // ---------------------------------------------------------------- queries

        private static JToken Safe(Func<JToken> f)
        {
            try { return f(); }
            catch (Exception ex) { return "ERR " + ex.GetType().Name; }
        }

        private static double R(float v) => Math.Round(v, 4);

        private static JObject Status()
        {
            var ui = GameUI.m_Instance;
            return new JObject
            {
                ["state"] = GameStateManager.GetState().ToString(),
                ["pending"] = GameStateManager.GetPendingState().ToString(),
                ["mode"] = Safe(() => GameManager.GetGameMode().ToString()),
                ["level"] = Safe(() => Game.GetLevelId()),
                ["levelName"] = Safe(() => Campaign.m_CurrentLevel != null ? Campaign.m_CurrentLevel.GetLocalizedDisplayNameWithPrefix() : ""),
                ["cameraBusy"] = Safe(() => CameraInterpolate.IsActive()),
                ["simulating"] = Bridge.IsSimulating(),
                ["passed"] = GameStateSim.m_LevelPassed,
                ["failed"] = GameStateSim.m_LevelFailed,
                ["hung"] = GameStateSim.m_LevelHung,
                ["t"] = R(GameStateSim.m_ElapsedSeconds),
                ["simT"] = Safe(() => R(SimClock())),
                ["breaks"] = GameStateSim.m_NumBridgeBreaks,
                ["cost"] = R(Budget.m_BridgeCost),
                ["budget"] = Budget.m_CashBudget,
                ["timeScale"] = R(Time.timeScale),
                ["simSpeed"] = Safe(() => BridgeSimSpeed.GetTimeScaleForDisplay()),
                ["paused"] = Safe(() => ui.m_TopBar.m_PausedSim),
                ["levelCompleteOpen"] = Safe(() => ui.m_LevelComplete.gameObject.activeInHierarchy),
                ["levelFailedOpen"] = Safe(() => ui.m_LevelFailed.gameObject.activeInHierarchy),
                ["popupOpen"] = Safe(() => ui.m_PopUpMessage.gameObject.activeInHierarchy || ui.m_PopUpTwoChoices.gameObject.activeInHierarchy),
                ["tutorial"] = Safe(() => ui.m_CampaignTutorial.gameObject.activeInHierarchy),
                ["levelInfoOpen"] = Safe(() => ui.m_LevelInfo.gameObject.activeInHierarchy),
                ["protect"] = Protect.Enabled,
                ["protectArmed"] = Protect.Armed,
            };
        }

        private static JToken Levels()
        {
            var worlds = new JArray();
            foreach (var w in CampaignWorlds.m_Instance.m_Worlds)
            {
                var levels = new JArray();
                foreach (var l in w.m_Levels)
                {
                    var id = l.m_Id;
                    levels.Add(new JObject
                    {
                        ["id"] = id,
                        ["num"] = l.m_NumberPrefix,
                        ["name"] = Safe(() => l.GetLocalizedDisplayNameWithoutPrefix()),
                        ["tutorial"] = l.IsTutorial(),
                        ["done"] = Campaign.m_CampaignProgress.HasCompletedLevel(id),
                        ["locked"] = Campaign.m_CampaignProgress.IsLocked(id),
                    });
                }
                worlds.Add(new JObject
                {
                    ["id"] = w.m_Id,
                    ["prefix"] = w.m_Prefix,
                    ["stars"] = w.m_NumStars,
                    ["name"] = Safe(() => w.GetDisplayName()),
                    ["levels"] = levels,
                });
            }
            return worlds;
        }

        // Generic projection of the game's plain proxy classes to JSON. Unity vector types
        // are flattened because Newtonsoft recurses forever on their computed properties.
        private static JToken Dump(object o, int depth = 0)
        {
            switch (o)
            {
                case null: return JValue.CreateNull();
                case string s: return s;
                case bool b: return b;
                case int i: return i;
                case long l: return l;
                case float f: return R(f);
                case double d: return d;
                case Enum e: return e.ToString();
                case Vector2 v: return new JArray(R(v.x), R(v.y));
                case Vector3 v: return new JArray(R(v.x), R(v.y), R(v.z));
                case Quaternion q: return new JArray(R(q.x), R(q.y), R(q.z), R(q.w));
                case byte[] _: return "<bytes>";
                case UnityEngine.Object u: return u ? u.name : null;
            }
            if (depth > 6) return o.ToString();
            if (o is IEnumerable list)
            {
                var arr = new JArray();
                foreach (var x in list) arr.Add(Dump(x, depth + 1));
                return arr;
            }
            var j = new JObject();
            foreach (var f in o.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance))
            {
                var name = f.Name.StartsWith("m_") ? f.Name.Substring(2) : f.Name;
                j[name] = Dump(f.GetValue(o), depth + 1);
            }
            return j;
        }

        private static JToken LevelInfo()
        {
            var d = Sandbox.m_CurrentLayoutData;
            if (d == null) return new JObject { ["error"] = "no layout loaded" };

            var materials = new JObject();
            foreach (var kv in BridgeMaterials.m_BridgeMaterials)
            {
                var m = kv.Value;
                var em = m.m_EdgeMaterial;
                materials[kv.Key.ToString()] = new JObject
                {
                    ["price"] = R(m.m_PricePerMeter),
                    ["maxLen"] = R(m.m_MaxLength),
                    ["strength"] = em ? R(em.strength) : 0,
                    ["tensionFactor"] = em ? R(em.tensionStrengthFactor) : 0,
                    ["isRope"] = em && em.isRope,
                    ["baseMass"] = em ? R(em.baseMass) : 0,
                    ["massPerMeter"] = em ? R(em.massPerMeter) : 0,
                    ["radius"] = em ? R(em.collisionRadius) : 0,
                };
            }

            var terrain = new JArray();
            foreach (var t in TerrainIslands.m_Terrains)
            {
                if (!t) continue;
                var polys = new JArray();
                if (TerrainPolys.GetValue(t) is IEnumerable shapes)
                {
                    foreach (Poly.Collide.PolygonShape ps in shapes)
                    {
                        var pts = new JArray();
                        foreach (var v in ps.verts) pts.Add(new JArray(R(v.x), R(v.y)));
                        polys.Add(pts);
                    }
                }
                var tp = t.transform.position;
                terrain.Add(new JObject
                {
                    ["type"] = t.m_TerrainIslandType.ToString(),
                    ["name"] = t.name,
                    ["pos"] = new JArray(R(tp.x), R(tp.y), R(tp.z)),
                    ["flipped"] = t.m_Flipped,
                    ["hidden"] = t.m_Hidden,
                    ["polys"] = polys,
                });
            }

            return new JObject
            {
                ["id"] = Safe(() => Game.GetLevelId()),
                ["name"] = Safe(() => Campaign.m_CurrentLevel != null ? Campaign.m_CurrentLevel.GetLocalizedDisplayNameWithPrefix() : ""),
                ["desc"] = Safe(() => Campaign.m_CurrentLevel != null ? Campaign.m_CurrentLevel.GetLocalizedDescription() : ""),
                ["nodeRadius"] = R(GameSettings.NodeRadius()),
                ["budget"] = new JObject
                {
                    ["cash"] = Budget.m_CashBudget,
                    ["hardLimit"] = Budget.GetHardBudgetLimit(),
                    ["road"] = Budget.m_RoadBudget,
                    ["wood"] = Budget.m_WoodBudget,
                    ["steel"] = Budget.m_SteelBudget,
                    ["hydraulic"] = Budget.m_HydraulicBudget,
                    ["rope"] = Budget.m_RopeBudget,
                    ["cable"] = Budget.m_CableBudget,
                    ["spring"] = Budget.m_SpringBudget,
                    ["pillar"] = Budget.m_PillarBudget,
                    ["allowWood"] = Budget.m_AllowWood,
                    ["allowSteel"] = Budget.m_AllowSteel,
                    ["allowHydraulic"] = Budget.m_AllowHydraulic,
                    ["allowRope"] = Budget.m_AllowRope,
                    ["allowCable"] = Budget.m_AllowCable,
                    ["allowSpring"] = Budget.m_AllowSpring,
                    ["allowPillar"] = Budget.m_AllowPillar,
                },
                ["materials"] = materials,
                ["terrainGeom"] = terrain,
                ["anchors"] = Dump(d.m_Anchors),
                ["prebuiltJoints"] = Dump(d.m_Bridge != null ? d.m_Bridge.m_BridgeJoints : null),
                ["prebuiltEdges"] = Dump(d.m_Bridge != null ? d.m_Bridge.m_BridgeEdges : null),
                ["buildZones"] = Dump(d.m_BuildZones),
                ["terrain"] = Dump(d.m_TerrainStretches),
                ["platforms"] = Dump(d.m_Platforms),
                ["ramps"] = Dump(d.m_Ramps),
                ["rocks"] = Dump(d.m_Rocks),
                ["water"] = Dump(d.m_WaterBlocks),
                ["pillars"] = Dump(d.m_Pillars),
                ["vehicles"] = Dump(d.m_Vehicles),
                ["checkpoints"] = Dump(d.m_Checkpoints),
                ["checkpointsLive"] = new JArray(Checkpoints.m_Checkpoints.Where(c => c).Select(c => new JObject
                {
                    ["x"] = R(c.transform.position.x),
                    ["y"] = R(c.transform.position.y),
                    ["vehicle"] = c.m_VehicleGuid,
                    ["stop"] = c.m_StopVehicle,
                })),
                ["stopTriggers"] = Dump(d.m_VehicleStopTriggers),
                ["restartPhases"] = Dump(d.m_VehicleRestartPhases),
                ["zedVehicles"] = Dump(d.m_ZedAxisVehicles),
                ["timelines"] = Dump(d.m_EventTimelines),
                ["flying"] = Dump(d.m_FlyingObjects),
                ["customShapes"] = Dump(d.m_CustomShapes),
                ["hydraulicsPhases"] = Dump(d.m_HydraulicsPhases),
            };
        }

        private static JToken BridgeInfo()
        {
            var joints = new JArray();
            foreach (var kv in BridgeJoints.GetJointDictionary())
            {
                var j = kv.Value;
                if (!j || !j.gameObject.activeInHierarchy) continue;
                var p = j.transform.position;
                joints.Add(new JObject
                {
                    ["id"] = kv.Key,
                    ["x"] = R(p.x),
                    ["y"] = R(p.y),
                    ["anchor"] = j.m_IsAnchor,
                    ["noBuild"] = j.m_NoBuild,
                    ["split"] = j.m_IsSplit,
                });
            }
            var edges = new JArray();
            foreach (var e in BridgeEdges.m_Edges)
            {
                if (!e || !e.gameObject.activeInHierarchy || e.m_IsDebris) continue;
                var pa = e.m_JointA.transform.position;
                var pb = e.m_JointB.transform.position;
                edges.Add(new JObject
                {
                    ["id"] = e.m_Guid,
                    ["m"] = e.m_Material.m_MaterialType.ToString(),
                    ["a"] = new JArray(R(pa.x), R(pa.y)),
                    ["b"] = new JArray(R(pb.x), R(pb.y)),
                    ["len"] = R(e.GetLength()),
                    ["prebuilt"] = e.IsPrebuilt(),
                    ["locked"] = e.IsLocked(),
                    ["partA"] = e.m_JointAPart.ToString(),
                    ["partB"] = e.m_JointBPart.ToString(),
                });
            }
            var result = new JObject { ["cost"] = R(Budget.CalculateBridgeCost()), ["budget"] = Budget.m_CashBudget, ["joints"] = joints, ["edges"] = edges };
            AddBridgeExtras(result);
            return result;
        }

        // ---------------------------------------------------------------- actions

        private static JToken Open(Job j)
        {
            var id = (string)j.Body["id"];
            var level = CampaignWorlds.m_Instance.GetLevelFromId(id);
            if (level == null) return new JObject { ["error"] = "no such level " + id };
            var ui = GameUI.m_Instance;
            var state = GameStateManager.GetState();
            if (Protect.Active) _restoreLastLevel = Profiles.m_ActiveProfile.m_LastLoadedCampaignLevelId ?? string.Empty;
            Campaign.m_LevelBeingPreloaded = level;
            if (state == GameState.MAIN_MENU)
            {
                GameStatePreloadingAssets.PreloadLevel(level.GetLayoutPath(), null, Campaign.DonePreloadFromMainMenu);
                if (ui.m_Campaign.gameObject.activeInHierarchy) ui.m_Campaign.Close();
                if (ui.m_MainMenuNew.gameObject.activeInHierarchy) ui.m_MainMenuNew.Close();
            }
            else
            {
                GameStatePreloadingAssets.PreloadLevel(level.GetLayoutPath(), null,
                    (path, slot) => DoneLevelPreload.Invoke(null, new object[] { path, slot }));
            }
            return new JObject { ["opening"] = id };
        }

        private static JToken Clear()
        {
            if (GameStateManager.GetState() != GameState.BUILD)
                return new JObject { ["error"] = "not in build mode" };
            DoClear.Invoke(GameUI.m_Instance.m_BuildToolBar, null);
            return Status();
        }

        private static BridgeJoint FindJoint(float x, float y)
        {
            const float tolerance = 0.02f;
            foreach (var kv in BridgeJoints.GetJointDictionary())
            {
                var j = kv.Value;
                if (!j || !j.gameObject.activeInHierarchy) continue;
                var p = j.transform.position;
                float dx = p.x - x, dy = p.y - y;
                if (dx * dx + dy * dy < tolerance * tolerance) return j;
            }
            return null;
        }

        // The material bar greys these out for the player; AllowPlacement alone does not check them.
        private static bool MaterialAllowed(BridgeMaterialType material)
        {
            switch (material)
            {
                case BridgeMaterialType.WOOD: return Budget.m_AllowWood;
                case BridgeMaterialType.STEEL: return Budget.m_AllowSteel;
                case BridgeMaterialType.HYDRAULICS: return Budget.m_AllowHydraulic;
                case BridgeMaterialType.ROPE: return Budget.m_AllowRope;
                case BridgeMaterialType.CABLE: return Budget.m_AllowCable;
                case BridgeMaterialType.SPRING: return Budget.m_AllowSpring;
                case BridgeMaterialType.REINFORCED_ROAD: return !SandboxSettings.m_NoReinforcedRoad;
                default: return true;
            }
        }

        private static string PlaceEdge(BridgeJoint from, BridgeJoint to, Vector3 target, BridgeMaterialType material)
        {
            BridgeJointPlacement.ClearTriangulateJoints();
            if (!MaterialAllowed(material)) return "FAIL_MATERIAL_NOT_ALLOWED";
            var previous = Bridge.m_BuildMaterialType;
            Bridge.m_BuildMaterialType = material;
            var result = BridgeJointPlacement.AllowPlacement(from, target);
            if (result == PlacementReturnValue.SUCCESS)
            {
                BridgeJointPlacement.ModForcePlacementPos(target);
                result = BridgeJointPlacement.TryFormEdgeBetweenJoints(from, to, material, preview: false);
            }
            Bridge.m_BuildMaterialType = previous;
            Bridge.CancelSelection();
            return result.ToString();
        }

        private static JToken SimStart()
        {
            if (GameStateManager.GetState() != GameState.BUILD)
                return new JObject { ["error"] = "not in build mode", ["state"] = GameStateManager.GetState().ToString() };
            if (CameraInterpolate.IsActive()) return new JObject { ["error"] = "camera busy" };
            GameUI.m_Instance.m_LevelInfo.Close();
            GameUI.m_Instance.m_TopBar.OnSim();
            return Status();
        }

        private static void InvokeHandler(object panel, string method)
        {
            panel.GetType().GetMethod(method, All).Invoke(panel, null);
        }

        private static JToken SimStop()
        {
            var ui = GameUI.m_Instance;
            if (ui.m_LevelComplete.gameObject.activeInHierarchy)
            {
                InvokeHandler(ui.m_LevelComplete, "OnRetry");
                return new JObject { ["closed"] = "LevelComplete" };
            }
            if (ui.m_LevelFailed.gameObject.activeInHierarchy)
            {
                InvokeHandler(ui.m_LevelFailed, "OnRetry");
                return new JObject { ["closed"] = "LevelFailed" };
            }
            if (GameStateManager.GetState() != GameState.SIM) return Status();
            if (CameraInterpolate.IsActive()) return new JObject { ["error"] = "camera busy" };
            ui.m_TopBar.OnExitSim();
            return Status();
        }

        private static JToken SimSpeed(Job j)
        {
            BridgeSimSpeed.SetSimulationSpeedAbsolute((float)j.Body["speed"]);
            GameUI.m_Instance.m_TopBar.ApplyChangesAfterSimulationSpeedChange();
            return Status();
        }

        private void FixedUpdate()
        {
            bool simulating = Bridge.IsSimulating() && GameStateManager.GetState() == GameState.SIM;
            if (simulating && !_wasSimulating)
            {
                Tracks.Clear();
                ResetTrace();
            }
            _wasSimulating = simulating;
            if (!simulating) return;
            TickPauseAt();

            float t = SimClock();
            RecordTrace(t);
            var edges = BridgeEdges.m_Edges;
            for (int i = 0; i < edges.Count; i++)
            {
                var e = edges[i];
                if (!e || e.m_IsDebris || e.m_Guid == null) continue;
                if (!Tracks.TryGetValue(e.m_Guid, out var track))
                {
                    if (!e.m_JointA || !e.m_JointB) continue;
                    var pa = e.m_JointA.transform.position;
                    var pb = e.m_JointB.transform.position;
                    track = new EdgeTrack
                    {
                        Id = e.m_Guid,
                        Mat = e.m_Material.m_MaterialType.ToString(),
                        Ax = pa.x, Ay = pa.y, Bx = pb.x, By = pb.y,
                        Len = e.GetLength(),
                    };
                    Tracks[e.m_Guid] = track;
                }
                var physics = e.m_PhysicsEdge;
                if (physics != null)
                {
                    float s = StressNormalized(physics);
                    track.Last = StressSigned(physics);
                    if (s > track.Max)
                    {
                        track.Max = s;
                        track.TMax = t;
                    }
                }
                if (e.m_IsBroken && !track.Broken)
                {
                    track.Broken = true;
                    track.TBroken = t;
                }
            }
        }

        private static JToken SimReport(Job j)
        {
            int top = (int?)j.Body["top"] ?? 500;
            var vehicles = new JArray();
            foreach (var v in Vehicles.m_Vehicles)
            {
                if (!v) continue;
                var p = v.transform.position;
                vehicles.Add(new JObject
                {
                    ["id"] = v.m_Guid,
                    ["name"] = v.name,
                    ["x"] = R(p.x),
                    ["y"] = R(p.y),
                    ["speed"] = R(v.Speed),
                    ["flag"] = v.m_ReachedVictoryFlag,
                    ["stuckFor"] = R(v.m_NumSecondsNoProgressWithMotorOn),
                });
            }
            var rows = new JArray();
            foreach (var t in Tracks.Values.OrderByDescending(x => x.Broken ? 9f : x.Max).Take(top))
            {
                rows.Add(new JObject
                {
                    ["m"] = t.Mat,
                    ["a"] = new JArray(R(t.Ax), R(t.Ay)),
                    ["b"] = new JArray(R(t.Bx), R(t.By)),
                    ["len"] = R(t.Len),
                    ["max"] = R(t.Max),
                    ["tMax"] = R(t.TMax),
                    ["now"] = R(t.Last),
                    ["broke"] = t.Broken,
                    ["tBroke"] = R(t.TBroken),
                });
            }
            var status = Status();
            status["hydraulics"] = HydraulicsStatus();
            status["vehicles"] = vehicles;
            status["edges"] = rows;
            return status;
        }

        private static JToken Say(Job j)
        {
            var text = (string)j.Body["text"];
            float seconds = (float?)j.Body["seconds"] ?? 5f;
            GameUI.ShowMessage(ScreenMessageLocation.TOP_CENTER, text, seconds);
            return new JObject { ["ok"] = true };
        }

        private IEnumerator ShotRoutine(Job job)
        {
            yield return new WaitForEndOfFrame();
            var name = SafeName((string)job.Body["name"]) ?? DateTime.Now.ToString("HHmmss");
            Directory.CreateDirectory(ShotDir);
            var path = Path.Combine(ShotDir, name + ".png");
            var texture = ScreenCapture.CaptureScreenshotAsTexture();
            try
            {
                File.WriteAllBytes(path, texture.EncodeToPNG());
                job.Finish(new JObject { ["path"] = path, ["w"] = texture.width, ["h"] = texture.height });
            }
            catch (Exception ex)
            {
                job.Finish(new JObject { ["error"] = ex.Message }, 500);
            }
            finally
            {
                UnityEngine.Object.Destroy(texture);
            }
        }
    }
}
