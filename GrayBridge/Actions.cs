// Foundations, hydraulics, split joints, sliders, editing and session protection.
// Every mutation mirrors what the matching mouse path does in the game, including its
// legality checks and undo recording.
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace GrayBridge
{
    // Whoever is at the controls owns the result.
    //
    // While the API is driving the game, nothing it does reaches the player's records: save slots,
    // auto-save, campaign and weekly challenge progress, Steam leaderboards and achievements.
    // The guard arms on API commands and disarms on the player's first real key or mouse press, or
    // after a minute without commands. A simulation the API starts stays guarded until it ends.
    //
    // It deliberately does not care where the bridge came from: when the player takes over a bridge
    // the API started, edits it or just presses play, the run is the player's and counts in full.
    internal static class Protect
    {
        public static bool Enabled = true;
        public static bool Armed;
        public static bool Active => Enabled && Armed;

        private static ManualLogSource _log;

        public static bool SkipVoid() => !Active;

        public static bool SkipTrue(ref bool __result)
        {
            if (!Active) return true;
            __result = true;
            return false;
        }

        // The game only asks this when Steam is online and the score qualifies.
        public static void NoUploadWhileActive(ref bool __result)
        {
            if (!__result || !Active) return;
            __result = false;
            _log?.LogInfo("leaderboard upload skipped: the API ran this simulation");
        }

        public static void Install(ManualLogSource log)
        {
            _log = log;

            var harmony = new Harmony(Plugin.Guid);
            // A missing target is logged as "protect: missing ...". After a game update, check the
            // BepInEx log for these lines before trusting the guard.
            void Patch(Type type, string method, string hook, bool postfix = false)
            {
                try
                {
                    var target = AccessTools.Method(type, method);
                    if (target == null)
                    {
                        log.LogWarning("protect: missing " + type.Name + "." + method);
                        return;
                    }
                    var h = new HarmonyMethod(typeof(Protect), hook);
                    if (postfix) harmony.Patch(target, postfix: h);
                    else harmony.Patch(target, prefix: h);
                }
                catch (Exception ex)
                {
                    log.LogError("protect: failed on " + type.Name + "." + method + ": " + ex.Message);
                }
            }

            Patch(typeof(BridgeSaveSlots), "Save", nameof(SkipTrue));
            Patch(typeof(BridgeSaveSlots), "SaveReserved", nameof(SkipTrue));
            Patch(typeof(BridgeSaveSlots), "DeleteReserved", nameof(SkipVoid));
            Patch(typeof(CampaignProgress), "MarkLevelAsCompleted", nameof(SkipVoid));
            Patch(typeof(CampaignProgress), "UnlockNextLevel", nameof(SkipVoid));
            Patch(typeof(CampaignProgress), "Save", nameof(SkipVoid));
            Patch(typeof(Campaign), "MaybeIncrementElapsedSeconds", nameof(SkipVoid));
            Patch(typeof(GameAchievements), "SaveFailedLevels", nameof(SkipVoid));
            Patch(typeof(GameAchievements), "SaveFailedSimChecksums", nameof(SkipVoid));
            Patch(typeof(Campaign), "SaveLastSolvedCampaignLevelId", nameof(SkipVoid));
            Patch(typeof(Profile), "SetLastPlayedLevelIDForWorld", nameof(SkipVoid));
            Patch(typeof(WeeklyChallengesProgress), "UpdateProgress", nameof(SkipVoid));
            Patch(typeof(GameStateSim), "ShouldUploadScoreToLeaderboards", nameof(NoUploadWhileActive), postfix: true);
            Patch(typeof(GameAchievements), "UnlockAchievement", nameof(SkipVoid));
            Patch(typeof(GameAchievements), "SetProgressStat", nameof(SkipVoid));
            Patch(typeof(GameAchievements), "DoEndLevelActions", nameof(SkipVoid));
        }
    }

    public partial class Runner
    {
        private static string SnapDir => Path.Combine(DataDir, "snapshots");

        private static readonly FieldInfo ClipPillarField = typeof(BridgePillarPlacement).GetField("m_ClipboardBridgePillar", All);
        private static readonly MethodInfo RecordPillar = typeof(BridgePillarPlacement).GetMethod("RecordPlacementForUndo", All);
        private static readonly FieldInfo SpringIntervalField = typeof(BridgeSprings).GetField("SPRING_SLIDER_INTERVAL", All);

        private static readonly HashSet<string> ReadOnlyPaths = new HashSet<string>
        {
            "/ping", "/status", "/levels", "/levels/info", "/level", "/bridge", "/sim", "/sim/frame", "/sim/trace", "/shot", "/say",
            "/snapshot/list",
        };

        // File names from requests may not climb out of the data folder.
        private static string SafeName(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            name = Path.GetFileName(name.Replace('/', '\\'));
            foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            name = name.Trim().TrimStart('.');
            return name.Length == 0 ? null : name;
        }

        private static float _pauseAt = -1f;
        private static string _restoreLastLevel;

        private static bool InBuild => GameStateManager.GetState() == GameState.BUILD;
        private static JObject Err(string why, int unused = 0) => new JObject { ["error"] = why };
        private static BridgeJoint JointAt(JToken p) => FindJoint((float)p[0], (float)p[1]);

        private static BridgeEdge EdgeFromSpec(JToken spec)
        {
            var a = spec is JArray ? spec[0] : spec["a"];
            var b = spec is JArray ? spec[1] : spec["b"];
            var ja = JointAt(a);
            var jb = JointAt(b);
            return ja && jb ? BridgeEdges.GetEdgeFromJoints(ja, jb) : null;
        }

        private JToken RouteExtra(Job j)
        {
            switch (j.Path)
            {
                case "/levels/info": return LevelsInfo();
                case "/pillar/add": return Outcome(PlacePillar((float)j.Body["x"], (float)j.Body["h"]));
                case "/pillar/remove": return RemovePillarCmd(j);
                case "/erase": return EraseCmd(j);
                case "/move": return MoveCmd(j);
                case "/split": return SplitCmd(j);
                case "/part": return PartCmd(j);
                case "/piston": return PistonCmd(j);
                case "/spring": return SpringCmd(j);
                case "/phase": return PhaseCmd(j);
                case "/three-way": return ThreeWayCmd(j);
                case "/undo": return UndoCmd(false);
                case "/redo": return UndoCmd(true);
                case "/snapshot/save": return SnapshotSave(j);
                case "/snapshot/load": return SnapshotLoad(j);
                case "/snapshot/list": return SnapshotList();
                case "/camera": return CameraCmd(j);
                case "/options": return OptionsCmd(j);
                case "/sim/pause": return SimPause(j);
                case "/sim/run-until": return SimRunUntil(j);
                case "/sim/frame": return SimFrame();
                case "/sim/trace": return Trace.DeepClone();
                default: return Err("unknown path " + j.Path);
            }
        }

        private static JToken Outcome(string result) =>
            new JObject { ["result"] = result, ["ok"] = result == "SUCCESS" || result == "OK" || result == "UNCHANGED" };

        // Second, independent way out: the player's saves must never depend on key detection alone.
        private const float ProtectIdleSeconds = 60f;
        private static float _lastApiCommand;

        // A run the API starts stays protected from the request until the sim has ended. Entering
        // SIM can take seconds of camera travel, and a stray click in that gap used to release the
        // guard, so the run's autosave and completion went into the player's profile.
        private static bool _botRunPending;
        private static bool _botRunEntered;

        private static void BeginBotRun()
        {
            _botRunPending = true;
            _botRunEntered = false;
        }

        private static void TickProtect()
        {
            var state = GameStateManager.GetState();
            if (_botRunPending)
            {
                if (state == GameState.SIM) _botRunEntered = true;
                else if (_botRunEntered || Time.realtimeSinceStartup - _lastApiCommand > ProtectIdleSeconds) _botRunPending = false;
            }
            if (Protect.Armed && !_botRunPending && state != GameState.SIM
                && (Input.anyKeyDown || Time.realtimeSinceStartup - _lastApiCommand > ProtectIdleSeconds))
            {
                Protect.Armed = false;
            }
            if (_restoreLastLevel != null && InBuild && GameStateManager.GetPendingState() == GameState.INVALID)
            {
                Profiles.m_ActiveProfile.m_LastLoadedCampaignLevelId = _restoreLastLevel;
                Profiles.SaveActiveProfile();
                _restoreLastLevel = null;
            }
        }

        private static JObject OptionsCmd(Job j)
        {
            if (j.Body["protect"] != null) Protect.Enabled = (bool)j.Body["protect"];
            return new JObject { ["protect"] = Protect.Enabled, ["armed"] = Protect.Armed };
        }

        // -------------------------------------------------------------- foundations

        private static string PlacePillar(float x, float height)
        {
            if (!InBuild) return "WRONG_MODE";
            if (!Budget.m_AllowPillar) return "FAIL_MATERIAL_NOT_ALLOWED";
            var clip = (ClipboardBridgePillar)ClipPillarField.GetValue(null);
            if (!clip) return "FAIL_NO_CLIPBOARD";

            Bridge.CancelSelection();
            var snapped = GameGrid.SnapPosToGrid(new Vector3(x, height, 0f));
            var state = GameStateManager.GetState();
            clip.gameObject.SetActive(true);
            try
            {
                clip.m_Outline.UpdateForGameState(state, GameUI.m_Instance.GetOutlineWidth(state));
                clip.transform.position = new Vector3(snapped.x, 0f, 0f);
                clip.transform.rotation = Quaternion.identity;
                clip.UpdateHeight(snapped.y);
                clip.UpdateAnchorIcon();
                clip.UpdatePolygonShapes();

                var allowed = BridgePillars.AllowedToPlaceClipboardBridgePillar(clip, Budget.m_PillarLeft);
                if (allowed != PlacementReturnValue.SUCCESS) return allowed.ToString();
                if (clip.m_Joint.IsBad()) return PlacementReturnValue.FAIL_NODE_ILLEGAL_POSITION.ToString();

                bool merge = clip.m_Joint.m_MergeIcon.activeInHierarchy;
                string anchor = merge ? clip.m_Joint.m_MergeBridgeJoint.m_Guid : string.Empty;
                var pos = merge ? clip.m_Joint.m_MergeBridgeJoint.transform.position : clip.transform.position;
                float total = clip.GetTotalHeight();
                BridgePillarPlacement.CancelPlacement();

                var pillar = BridgePillars.Create(Prefabs.m_Instance.m_BridgePillar, total, new Vector3(pos.x, 0f, 0f),
                    Quaternion.identity, Utils.GenerateUniqueId(), anchor);
                if (!pillar) return "FAIL";
                pillar.SetColor(BridgePillars.m_NormalColor);
                pillar.EnableOutline(true);
                RecordPillar.Invoke(null, new object[] { pillar, anchor });
                InterfaceAudio.Play("ui_build_terrain_place");
                return "SUCCESS";
            }
            finally
            {
                if (clip.gameObject.activeSelf) BridgePillarPlacement.CancelPlacement();
            }
        }

        private static BridgePillar PillarNear(float x)
        {
            var found = BridgePillars.m_BridgePillars.Where(p => p && p.gameObject.activeInHierarchy)
                .OrderBy(p => Mathf.Abs(p.transform.position.x - x)).FirstOrDefault();
            return found && Mathf.Abs(found.transform.position.x - x) < 0.3f ? found : null;
        }

        private static readonly Type ActionsType = typeof(Bridge).Assembly.GetType("BridgeActions");

        private static void CallActions(string method, params object[] args)
        {
            var types = args.Select(a => a.GetType()).ToArray();
            ActionsType.GetMethod(method, All, null, types, null).Invoke(null, args);
        }

        // BridgeActions is internal to the game assembly; this feeds the same undo stack the mouse uses.
        private static void Recorded(string method, params object[] args)
        {
            CallActions("StartRecording");
            CallActions(method, args);
            CallActions("FlushRecording");
        }

        private static void DeleteSelected()
        {
            BridgeSelectionSet.DeleteSelectionSet();
            CallActions("FlushRecording");
            BridgeSelectionSet.CancelSelection();
        }

        private static JToken RemovePillarCmd(Job j)
        {
            if (!InBuild) return Err("not in build mode");
            var pillar = PillarNear((float)j.Body["x"]);
            if (!pillar) return Err("no foundation near x");
            if (pillar.IsLocked()) return Err("foundation is locked");
            BridgeSelectionSet.CancelSelection();
            BridgeSelectionSet.SelectBridgePillar(pillar);
            DeleteSelected();
            return Outcome("OK");
        }

        // -------------------------------------------------------------- editing

        private static JToken EraseCmd(Job j)
        {
            if (!InBuild) return Err("not in build mode");
            var failures = new JArray();
            BridgeSelectionSet.CancelSelection();
            if (j.Body["edges"] is JArray edges)
            {
                foreach (var spec in edges)
                {
                    var edge = EdgeFromSpec(spec);
                    if (!edge) failures.Add(new JObject { ["edge"] = spec, ["why"] = "NOT_FOUND" });
                    else if (edge.IsLocked()) failures.Add(new JObject { ["edge"] = spec, ["why"] = "LOCKED" });
                    else BridgeSelectionSet.SelectEdge(edge);
                }
            }
            if (j.Body["joints"] is JArray joints)
            {
                foreach (var at in joints)
                {
                    var joint = JointAt(at);
                    if (!joint) failures.Add(new JObject { ["joint"] = at, ["why"] = "NOT_FOUND" });
                    else BridgeSelectionSet.SelectJointAndConnectedEdges(joint);
                }
            }
            if (!BridgeSelectionSet.IsEmpty()) DeleteSelected();
            return new JObject { ["failed"] = failures.Count, ["failures"] = failures, ["cost"] = R(Budget.CalculateBridgeCost()) };
        }

        private static JToken MoveCmd(Job j)
        {
            if (!InBuild) return Err("not in build mode");
            var joint = JointAt(j.Body["at"]);
            if (!joint) return Err("no joint there");
            if (joint.m_IsAnchor) return Err("cannot move an anchor");
            if (joint.IsConnectedToLockedPrebuilt()) return Err("connected to locked prebuilt");
            if (CampaignTutorial.BlockMoveAction() || BridgeTrace.IsFilling()) return Err("move blocked");
            var from = joint.transform.position;
            var to = new Vector3((float)j.Body["to"][0], (float)j.Body["to"][1], from.z);
            if (!BridgeJointMovement.ModMoveJointToPointLegally(joint, to)) return Outcome("FAIL_ILLEGAL_POSITION");
            joint.m_BuildPos = joint.transform.position;
            Recorded("Translate", joint, to - from);
            joint.TryRecreateSpringVisualizationForAttachedEdges();
            return Outcome("OK");
        }

        private static JToken UndoCmd(bool redo)
        {
            if (!InBuild) return Err("not in build mode");
            if (redo)
            {
                if (!BridgeRedo.CanRedo()) return Outcome("NOTHING_TO_REDO");
                BridgeRedo.Redo();
            }
            else
            {
                if (!BridgeUndo.CanUndo()) return Outcome("NOTHING_TO_UNDO");
                BridgeUndo.Undo();
            }
            return Outcome("OK");
        }

        // -------------------------------------------------------------- split joints

        private static string SetSplit(BridgeJoint joint, bool on)
        {
            if (joint.m_IsSplit == on) return "UNCHANGED";
            BridgeJointPlacement.ProcessDoubleClickOnJoint(joint);
            return joint.m_IsSplit == on ? "OK" : "FAIL_NO_HYDRAULIC_PHASES_OR_BLOCKED";
        }

        private static JToken SplitCmd(Job j)
        {
            if (!InBuild) return Err("not in build mode");
            var joint = JointAt(j.Body["at"]);
            if (!joint) return Err("no joint there");
            return Outcome(SetSplit(joint, (bool?)j.Body["on"] ?? true));
        }

        private static string SetPart(BridgeEdge edge, BridgeJoint joint, SplitJointPart part)
        {
            if (!joint.m_IsSplit) return "FAIL_NOT_SPLIT";
            var selector = edge.m_JointA == joint ? edge.m_JointSelectorA : edge.m_JointB == joint ? edge.m_JointSelectorB : null;
            if (!selector) return "FAIL_NO_SELECTOR";
            for (int i = 0; i < 4; i++)
            {
                var current = edge.m_JointA == joint ? edge.m_JointAPart : edge.m_JointBPart;
                if (current == part) return i == 0 ? "UNCHANGED" : "OK";
                selector.Cycle(true);
            }
            return "FAIL_PART_UNREACHABLE";
        }

        private static JToken PartCmd(Job j)
        {
            if (!InBuild) return Err("not in build mode");
            var joint = JointAt(j.Body["at"]);
            var edge = EdgeFromSpec(j.Body);
            if (!joint || !edge) return Err("joint or edge not found");
            return Outcome(SetPart(edge, joint, (SplitJointPart)Enum.Parse(typeof(SplitJointPart), (string)j.Body["part"], true)));
        }

        private static JToken ThreeWayCmd(Job j)
        {
            SandboxSettings.m_ThreeWaySplitJointsEnabled = (bool?)j.Body["on"] ?? true;
            return new JObject { ["threeWay"] = SandboxSettings.m_ThreeWaySplitJointsEnabled };
        }

        // -------------------------------------------------------------- sliders

        // Target length runs 50%..150% of the built length as the slider runs 0..1.
        private static string SetPiston(BridgeEdge edge, float scale)
        {
            var piston = Pistons.GetPistonOnEdge(edge);
            if (!piston) return "FAIL_NOT_A_PISTON";
            if (edge.IsLocked()) return "FAIL_LOCKED";
            if (!CampaignTutorial.CanShowPistonSlider(piston.m_Slider)) return "FAIL_BLOCKED_BY_TUTORIAL";
            float value = Mathf.Clamp01(scale - 0.5f);
            float delta = value - piston.m_Slider.GetNormalizedValue();
            piston.m_Slider.SetNormalizedValue(value);
            edge.ReinitHydraulicVisualization();
            if (!Mathf.Approximately(delta, 0f)) Recorded("TranslatePistonSlider", piston, delta);
            return "OK";
        }

        private static JToken PistonCmd(Job j)
        {
            if (!InBuild) return Err("not in build mode");
            var edge = EdgeFromSpec(j.Body);
            if (!edge) return Err("edge not found");
            return Outcome(SetPiston(edge, (float)j.Body["scale"]));
        }

        // Free length runs 200%..50% of the built length as the slider runs 0..1, in the
        // same percent steps as the in-game slider.
        private static string SetSpring(BridgeEdge edge, float freeLength)
        {
            if (!SandboxSettings.m_SpringAdjustmentsAllowed) return "FAIL_SPRING_ADJUST_NOT_ALLOWED";
            var spring = edge.m_SpringCoilVisualization;
            if (!spring) return "FAIL_NOT_A_SPRING";
            if (edge.IsLocked()) return "FAIL_LOCKED";
            float raw = freeLength >= 1f ? 0.5f * (2f - freeLength) : 0.5f + (1f - freeLength);
            int step = SpringIntervalField != null ? Convert.ToInt32(SpringIntervalField.GetValue(null)) : 5;
            float value = Mathf.Clamp01(Mathf.RoundToInt(raw * 100f / step) * step / 100f);
            float delta = value - spring.m_Slider.GetNormalizedValue();
            spring.m_Slider.SetNormalizedValue(value);
            spring.RefreshVisualization();
            if (!Mathf.Approximately(delta, 0f)) Recorded("TranslateSpringSlider", spring, delta);
            return "OK";
        }

        private static JToken SpringCmd(Job j)
        {
            if (!InBuild) return Err("not in build mode");
            var edge = EdgeFromSpec(j.Body);
            if (!edge) return Err("edge not found");
            return Outcome(SetSpring(edge, (float)j.Body["free"]));
        }

        // -------------------------------------------------------------- hydraulic phases

        private static List<HydraulicsPhase> OrderedPhases() =>
            HydraulicsPhases.m_Phases.Where(p => p).OrderBy(p =>
            {
                var stage = EventTimelines.GetStageWithUnit(p.gameObject);
                return stage ? stage.m_AbsoluteStageIndex : int.MaxValue;
            }).ToList();

        private static HydraulicsPhase ResolvePhase(JToken token)
        {
            var phases = OrderedPhases();
            if (token.Type == JTokenType.Integer)
            {
                int index = (int)token;
                return index >= 0 && index < phases.Count ? phases[index] : null;
            }
            return HydraulicsPhases.FindByGuid((string)token);
        }

        private static void ApplyPhase(JObject spec, JArray failures)
        {
            void Fail(string why) => failures.Add(new JObject { ["phase"] = spec["phase"], ["why"] = why });
            if (!SandboxSettings.m_HydraulicControllerEnabled)
            {
                Fail("HYDRAULIC_CONTROLLER_DISABLED");
                return;
            }
            var phase = ResolvePhase(spec["phase"]);
            var ctrl = phase ? HydraulicsController.FindControllerPhaseWithHydraulicsPhase(phase) : null;
            if (ctrl == null)
            {
                Fail("NO_SUCH_PHASE");
                return;
            }

            if ((bool?)spec["all"] == true)
            {
                HydraulicsController.AddAllPistonsToPhase(phase);
                HydraulicsController.AddAllSplitJointsToPhase(phase);
                HydraulicsController.EnableNewAdditionsFromPhase(phase);
            }
            if ((bool?)spec["none"] == true)
            {
                HydraulicsController.RemoveAllPistonsFromPhase(phase);
                HydraulicsController.RemoveAllSplitJointsFromPhase(phase);
                HydraulicsController.DisableNewAdditionsFromPhase(phase);
            }

            if (spec["pistons"] is JArray pistonSpecs)
            {
                var wanted = new HashSet<Piston>();
                foreach (var item in pistonSpecs)
                {
                    var edge = EdgeFromSpec(item);
                    var piston = edge ? Pistons.GetPistonOnEdge(edge) : null;
                    if (piston) wanted.Add(piston);
                    else failures.Add(new JObject { ["piston"] = item, ["why"] = "NOT_FOUND" });
                }
                foreach (var piston in Pistons.m_Pistons.ToList())
                {
                    if (piston && piston.gameObject.activeInHierarchy && ctrl.m_Pistons.Contains(piston) != wanted.Contains(piston))
                        HydraulicsController.TogglePiston(phase, piston);
                }
            }

            if (spec["splits"] is JArray splitSpecs)
            {
                var wanted = new Dictionary<BridgeJoint, SplitJointState>();
                foreach (var item in splitSpecs)
                {
                    var joint = JointAt(item is JArray ? item : item["at"]);
                    if (!joint || !joint.m_IsSplit)
                    {
                        failures.Add(new JObject { ["split"] = item, ["why"] = "NOT_A_SPLIT_JOINT" });
                        continue;
                    }
                    var state = item is JObject && item["state"] != null
                        ? (SplitJointState)Enum.Parse(typeof(SplitJointState), (string)item["state"], true)
                        : SplitJointState.ALL_SPLIT;
                    wanted[joint] = state;
                }
                foreach (var split in ctrl.m_SplitJoints.ToList())
                {
                    if (!wanted.ContainsKey(split.m_BridgeJoint))
                        HydraulicsController.RemoveSplitJointFromPhase(split.m_BridgeJoint, split.m_SplitJointState, phase);
                }
                foreach (var kv in wanted)
                {
                    if (!ctrl.AffectsSplitJoint(kv.Key))
                    {
                        kv.Key.m_SplitJointState = kv.Value;
                        HydraulicsController.AddSplitJointToPhase(kv.Key, phase);
                    }
                    HydraulicsController.SetSplitJointStateForPhase(phase, kv.Key, kv.Value);
                }
            }

            if (spec["acceptNew"] != null)
            {
                if ((bool)spec["acceptNew"]) HydraulicsController.EnableNewAdditionsFromPhase(phase);
                else HydraulicsController.DisableNewAdditionsFromPhase(phase);
            }
        }

        private static JToken PhaseCmd(Job j)
        {
            if (!InBuild) return Err("not in build mode");
            var failures = new JArray();
            ApplyPhase(j.Body, failures);
            return new JObject { ["failed"] = failures.Count, ["failures"] = failures };
        }

        // -------------------------------------------------------------- blueprint build

        private IEnumerator BuildRoutine(Job job)
        {
            if (!InBuild)
            {
                job.Finish(new JObject { ["error"] = "not in build mode" }, 409);
                yield break;
            }
            GameUI.m_Instance.m_LevelInfo.Close();
            var body = job.Body;
            float delay = (float?)body["delay"] ?? 0f;
            if ((bool?)body["clear"] ?? false)
            {
                DoClear.Invoke(GameUI.m_Instance.m_BuildToolBar, null);
                yield return null;
            }

            var failures = new JArray();
            int placedPillars = 0;
            if (body["pillars"] is JArray pillars)
            {
                foreach (JObject item in pillars)
                {
                    string rv;
                    try { rv = PlacePillar((float)item["x"], (float)item["h"]); }
                    catch (Exception ex) { rv = "EXCEPTION " + ex.Message; }
                    if (rv == "SUCCESS") placedPillars++;
                    else failures.Add(new JObject { ["pillar"] = item, ["why"] = rv });
                    if (delay > 0f) yield return new WaitForSecondsRealtime(delay * 3f);
                    else yield return null;
                }
            }

            int placed = 0;
            var pending = body["edges"] is JArray list ? list.Cast<JObject>().ToList() : new List<JObject>();
            bool progress = true;
            while (pending.Count > 0 && progress)
            {
                progress = false;
                for (int i = 0; i < pending.Count;)
                {
                    var item = pending[i];
                    float ax = (float)item["a"][0], ay = (float)item["a"][1];
                    float bx = (float)item["b"][0], by = (float)item["b"][1];
                    var ja = FindJoint(ax, ay);
                    var jb = FindJoint(bx, by);
                    if (ja == null && jb == null)
                    {
                        i++;
                        continue;
                    }
                    if (ja == null)
                    {
                        ja = jb;
                        jb = null;
                        bx = ax;
                        by = ay;
                    }
                    pending.RemoveAt(i);
                    progress = true;

                    var material = (BridgeMaterialType)Enum.Parse(typeof(BridgeMaterialType), (string)item["m"], true);
                    string rv;
                    try { rv = PlaceEdge(ja, jb, new Vector3(bx, by, 0f), material); }
                    catch (Exception ex) { rv = "EXCEPTION " + ex.Message; }
                    if (rv == "SUCCESS")
                    {
                        placed++;
                        var edge = BridgeEdges.GetEdgeFromJoints(ja, FindJoint(bx, by));
                        if (edge && item["scale"] != null)
                        {
                            var sub = SetPiston(edge, (float)item["scale"]);
                            if (sub != "OK") failures.Add(new JObject { ["edge"] = item, ["why"] = sub });
                        }
                        if (edge && item["free"] != null)
                        {
                            var sub = SetSpring(edge, (float)item["free"]);
                            if (sub != "OK") failures.Add(new JObject { ["edge"] = item, ["why"] = sub });
                        }
                    }
                    else
                    {
                        failures.Add(new JObject { ["edge"] = item, ["why"] = rv });
                    }
                    if (delay > 0f) yield return new WaitForSecondsRealtime(delay);
                    else if (placed % 20 == 0) yield return null;
                }
            }
            foreach (var item in pending) failures.Add(new JObject { ["edge"] = item, ["why"] = "NO_CONNECTED_JOINT" });

            if (body["splits"] is JArray splits)
            {
                foreach (var at in splits)
                {
                    var joint = JointAt(at);
                    var rv = joint ? SetSplit(joint, true) : "NOT_FOUND";
                    if (rv != "OK" && rv != "UNCHANGED") failures.Add(new JObject { ["split"] = at, ["why"] = rv });
                }
            }
            if (body["parts"] is JArray parts)
            {
                foreach (JObject item in parts)
                {
                    var joint = JointAt(item["at"]);
                    var edge = EdgeFromSpec(item);
                    var rv = joint && edge
                        ? SetPart(edge, joint, (SplitJointPart)Enum.Parse(typeof(SplitJointPart), (string)item["part"], true))
                        : "NOT_FOUND";
                    if (rv != "OK" && rv != "UNCHANGED") failures.Add(new JObject { ["part"] = item, ["why"] = rv });
                }
            }
            if (body["phases"] is JArray phases)
            {
                foreach (JObject spec in phases) ApplyPhase(spec, failures);
            }

            yield return null;
            Budget.UpdateManual();
            job.Finish(new JObject
            {
                ["placed"] = placed,
                ["pillars"] = placedPillars,
                ["failed"] = failures.Count,
                ["failures"] = failures,
                ["cost"] = R(Budget.m_BridgeCost),
                ["budget"] = Budget.m_CashBudget,
            });
        }

        // -------------------------------------------------------------- queries

        private static JToken LevelsInfo()
        {
            var rows = new JArray();
            foreach (var world in CampaignWorlds.m_Instance.m_Worlds)
            {
                foreach (var level in world.m_Levels)
                {
                    try
                    {
                        var d = SandboxLayout.Load(level.GetLayoutPath());
                        rows.Add(new JObject
                        {
                            ["id"] = level.m_Id,
                            ["num"] = level.m_NumberPrefix,
                            ["name"] = Safe(() => level.GetLocalizedDisplayNameWithoutPrefix()),
                            ["done"] = Campaign.m_CampaignProgress.HasCompletedLevel(level.m_Id),
                            ["tutorial"] = level.IsTutorial(),
                            ["budget"] = Dump(d.m_Budget),
                            ["phases"] = d.m_HydraulicsPhases.Count,
                            ["vehicles"] = d.m_Vehicles.Count,
                            ["anchors"] = d.m_Anchors.Count,
                            ["buildZones"] = d.m_BuildZones.Count,
                            ["prebuilts"] = d.m_Bridge != null && d.m_Bridge.HasPrebuilts(),
                        });
                    }
                    catch (Exception ex)
                    {
                        rows.Add(new JObject { ["id"] = level.m_Id, ["error"] = ex.Message });
                    }
                }
            }
            return rows;
        }

        private static string Key(Vector3 p) => R(p.x) + "," + R(p.y);

        private static void AddBridgeExtras(JObject o)
        {
            var phases = OrderedPhases();
            var phaseRows = new JArray();
            for (int i = 0; i < phases.Count; i++)
            {
                var ctrl = HydraulicsController.FindControllerPhaseWithHydraulicsPhase(phases[i]);
                var phase = phases[i];
                phaseRows.Add(new JObject
                {
                    ["i"] = i,
                    ["guid"] = phase.m_Guid,
                    ["label"] = Safe(() => EventTimelines.GetStageLabelForUnit(phase.gameObject)),
                    ["delay"] = R(phase.m_TimeDelaySeconds),
                    ["pistons"] = ctrl != null ? ctrl.m_Pistons.Count : 0,
                    ["splits"] = ctrl != null ? ctrl.m_SplitJoints.Count : 0,
                    ["acceptNew"] = ctrl != null && !ctrl.m_DisableNewAdditions,
                });
            }
            o["phases"] = phaseRows;

            var pistons = new JArray();
            foreach (var p in Pistons.m_Pistons.Where(x => x && x.gameObject.activeInHierarchy))
            {
                var a = p.m_JointA.transform.position;
                var b = p.m_JointB.transform.position;
                pistons.Add(new JObject
                {
                    ["a"] = new JArray(R(a.x), R(a.y)),
                    ["b"] = new JArray(R(b.x), R(b.y)),
                    ["scale"] = R(p.GetTargetLengthScale()),
                    ["phases"] = new JArray(Enumerable.Range(0, phases.Count).Where(i => HydraulicsController.PhaseAffectsPiston(phases[i], p))),
                });
            }
            o["pistons"] = pistons;

            var springs = new JArray();
            foreach (var s in BridgeSprings.m_BridgeSprings.Where(x => x && x.m_ParentEdge && x.m_ParentEdge.gameObject.activeInHierarchy))
            {
                var a = s.m_ParentEdge.m_JointA.transform.position;
                var b = s.m_ParentEdge.m_JointB.transform.position;
                springs.Add(new JObject
                {
                    ["a"] = new JArray(R(a.x), R(a.y)),
                    ["b"] = new JArray(R(b.x), R(b.y)),
                    ["free"] = s.GetTargetFreeLengthPercent() / 100.0,
                });
            }
            o["springs"] = springs;

            var pillars = new JArray();
            foreach (var p in BridgePillars.m_BridgePillars.Where(x => x && x.gameObject.activeInHierarchy))
            {
                pillars.Add(new JObject
                {
                    ["x"] = R(p.transform.position.x),
                    ["h"] = R(p.GetTotalHeight()),
                    ["cost"] = R(p.Cost()),
                    ["locked"] = p.IsLocked(),
                });
            }
            o["pillars"] = pillars;

            var splits = new JArray();
            foreach (var kv in BridgeJoints.GetJointDictionary())
            {
                var joint = kv.Value;
                if (!joint || !joint.gameObject.activeInHierarchy || !joint.m_IsSplit) continue;
                var p = joint.transform.position;
                var states = new JObject();
                for (int i = 0; i < phases.Count; i++)
                {
                    if (HydraulicsController.PhaseAffectsSplitJoint(phases[i], joint))
                        states[i.ToString()] = HydraulicsController.GetSplitJointStateForPhase(phases[i], joint).ToString();
                }
                splits.Add(new JObject { ["at"] = new JArray(R(p.x), R(p.y)), ["phases"] = states });
            }
            o["splits"] = splits;
            o["threeWay"] = SandboxSettings.m_ThreeWaySplitJointsEnabled;
            o["canUndo"] = BridgeUndo.CanUndo();
            o["canRedo"] = BridgeRedo.CanRedo();
        }

        private static JObject HydraulicsStatus()
        {
            var controller = Main.m_Instance.m_HydraulicController;
            return new JObject
            {
                ["stage"] = controller.currentStage.ToString(),
                ["set"] = controller.currentSetIndex,
                ["moving"] = controller.IsMoving(),
            };
        }

        // Read-only time series of everything that moves besides the bridge, sampled on the
        // physics clock so that pausing or changing the sim speed cannot distort it.
        private const float TraceInterval = 0.05f;
        private static readonly JArray Trace = new JArray();
        private static float _nextTraceAt;

        private static void ResetTrace()
        {
            Trace.Clear();
            _nextTraceAt = 0f;
        }

        private static void RecordTrace(float t)
        {
            if (t < _nextTraceAt) return;
            _nextTraceAt = t + TraceInterval;
            var shapes = new JArray();
            foreach (var s in CustomShapes.m_Shapes)
            {
                if (!s || s.m_Behavior == CustomShapeBehavior.STATIC) continue;
                var p = s.transform.position;
                shapes.Add(new JObject { ["kind"] = s.m_Behavior.ToString(), ["x"] = R(p.x), ["y"] = R(p.y), ["rot"] = R(s.transform.eulerAngles.z) });
            }
            var vehicles = new JArray();
            foreach (var v in Vehicles.m_Vehicles)
            {
                if (!v) continue;
                var p = v.transform.position;
                float top = float.MinValue;
                foreach (var r in v.GetComponentsInChildren<MeshRenderer>()) top = Mathf.Max(top, r.bounds.max.y);
                vehicles.Add(new JObject { ["x"] = R(p.x), ["y"] = R(p.y), ["speed"] = R(v.Speed), ["top"] = R(top) });
            }
            Trace.Add(new JObject { ["t"] = R(t), ["shapes"] = shapes, ["vehicles"] = vehicles });
        }

        private static JToken SimFrame()
        {
            var joints = new JArray();
            foreach (var kv in BridgeJoints.GetJointDictionary())
            {
                var j = kv.Value;
                if (!j || !j.gameObject.activeInHierarchy) continue;
                var p = j.transform.position;
                joints.Add(new JObject { ["id"] = kv.Key, ["x"] = R(p.x), ["y"] = R(p.y), ["anchor"] = j.m_IsAnchor });
            }
            var edges = new JArray();
            foreach (var e in BridgeEdges.m_Edges)
            {
                if (!e || !e.gameObject.activeInHierarchy || e.m_IsDebris || !e.m_JointA || !e.m_JointB) continue;
                edges.Add(new JObject
                {
                    ["m"] = e.m_Material.m_MaterialType.ToString(),
                    ["a"] = e.m_JointA.m_Guid,
                    ["b"] = e.m_JointB.m_Guid,
                    ["s"] = e.m_PhysicsEdge != null ? R(StressSigned(e.m_PhysicsEdge)) : 0,
                });
            }
            var result = Status();
            result["hydraulics"] = HydraulicsStatus();
            result["joints"] = joints;
            result["edges"] = edges;
            return result;
        }

        // -------------------------------------------------------------- sim, camera, snapshots

        private static JToken SimPause(Job j)
        {
            var bar = GameUI.m_Instance.m_TopBar;
            var on = (bool?)j.Body["on"];
            if (on == null || on.Value != bar.m_PausedSim) bar.TogglePauseSim();
            return Status();
        }

        private static JToken SimRunUntil(Job j)
        {
            _pauseAt = (float)j.Body["t"];
            var bar = GameUI.m_Instance.m_TopBar;
            if (bar.m_PausedSim) bar.TogglePauseSim();
            return Status();
        }

        // GameStateSim.m_ElapsedSeconds keeps counting while paused; the physics world's own
        // clock only advances on real steps, so that is the one to schedule against.
        private static float SimClock() => Main.m_Instance.m_World.timeElapsed;

        private static void TickPauseAt()
        {
            if (_pauseAt < 0f || SimClock() < _pauseAt) return;
            _pauseAt = -1f;
            var bar = GameUI.m_Instance.m_TopBar;
            if (!bar.m_PausedSim) bar.TogglePauseSim();
        }

        private static JToken CameraCmd(Job j)
        {
            var b = j.Body;
            if (b["view"] != null)
            {
                var type = (PointOfViewType)Enum.Parse(typeof(PointOfViewType), (string)b["view"], true);
                PointsOfView.RotateTo(type, (float?)b["seconds"] ?? 0.5f);
                if (GameStateManager.GetState() == GameState.SIM) GameUI.m_Instance.m_SimToolBar.HighlightPointOfView(type);
            }
            var cam = Cameras.MainCamera();
            if (b["x"] != null)
            {
                var p = cam.transform.position;
                cam.transform.position = new Vector3((float)b["x"], (float)b["y"], p.z);
                PointsOfView.UpdatePivotBasedOnCamera();
            }
            if (b["size"] != null) Cameras.SetOrthographicSize((float)b["size"]);
            var pos = cam.transform.position;
            return new JObject { ["x"] = R(pos.x), ["y"] = R(pos.y), ["z"] = R(pos.z), ["size"] = R(Cameras.GetOrthographicSize()) };
        }

        private static string SnapPath(string name)
        {
            var dir = Path.Combine(SnapDir, Game.GetLevelId());
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, (SafeName(name) ?? "unnamed") + ".bridge");
        }

        private static JToken SnapshotSave(Job j)
        {
            if (!InBuild) return Err("not in build mode");
            var path = SnapPath((string)j.Body["name"]);
            File.WriteAllBytes(path, BridgeSave.SerializeBinary());
            return new JObject { ["path"] = path, ["cost"] = R(Budget.CalculateBridgeCost()) };
        }

        private static JToken SnapshotLoad(Job j)
        {
            if (!InBuild) return Err("not in build mode");
            var path = SnapPath((string)j.Body["name"]);
            if (!File.Exists(path)) return Err("no snapshot " + path);
            var data = Bridge.ClearAndLoadBinary(File.ReadAllBytes(path));
            if (data != null)
            {
                BridgeCheat.CheckForCheating(Sandbox.m_CurrentLayoutData, data, Game.GetLevelId());
                Bridge.Sanitize();
            }
            return new JObject { ["loaded"] = path, ["cost"] = R(Budget.CalculateBridgeCost()) };
        }

        private static JToken SnapshotList()
        {
            var dir = Path.Combine(SnapDir, Game.GetLevelId());
            var names = new JArray();
            if (Directory.Exists(dir))
                foreach (var f in Directory.GetFiles(dir, "*.bridge")) names.Add(Path.GetFileNameWithoutExtension(f));
            return names;
        }
    }
}
