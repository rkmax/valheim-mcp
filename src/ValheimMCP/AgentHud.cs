using System;
using System.Globalization;
using TMPro;
using UnityEngine;

namespace ValheimMCP
{
    /// <summary>
    ///     One line at the top centre of the screen saying what the running action job is
    ///     doing, then for a few seconds why it ended. The text is a clone of the game's own
    ///     centre message (<c>MessageHud.m_messageCenterText</c>) under the HUD's root canvas,
    ///     so it has the game's font and outline; it never goes through
    ///     <c>MessageHud.ShowMessage</c>, so nothing lands in the message log or replaces a
    ///     game message. Hidden with the HUD (<c>Hud.IsVisible</c>) and when
    ///     <c>hud.agentStatus</c> is false. Main thread only.
    /// </summary>
    internal static class AgentHud
    {
        private const float EndShowSeconds = 4f;
        private const float FontScale = 0.6f;   // of the centre message's font size
        private const float TopMargin = 80f;    // canvas units from the top edge
        private static readonly Vector2 Size = new Vector2(1600f, 60f);

        private static TMP_Text _text;
        private static string _end;
        private static float _endUntil;

        /// <summary>Refresh the line from the job slot. Called every frame from the plugin's Update.</summary>
        public static void Update()
        {
            var line = Actions.StatusLine(out var ended);
            if (ended != null)
            {
                _end = ended;
                _endUntil = Time.unscaledTime + EndShowSeconds;
            }
            if (line == null && _end != null && Time.unscaledTime < _endUntil) line = _end;

            var show = line != null && ModConfig.HudAgentStatus && Player.m_localPlayer != null &&
                       Hud.instance != null && Hud.instance.IsVisible();
            if (!show)
            {
                if (_text != null && _text.gameObject.activeSelf) _text.gameObject.SetActive(false);
                return;
            }
            // A destroyed clone (the HUD goes away on logout) compares equal to null.
            if (_text == null && !Create()) return;
            if (!_text.gameObject.activeSelf) _text.gameObject.SetActive(true);
            if (_text.text != line) _text.text = line;
        }

        private static bool Create()
        {
            var src = MessageHud.instance != null ? MessageHud.instance.m_messageCenterText : null;
            if (src == null || src.canvas == null) return false;
            _text = UnityEngine.Object.Instantiate(src, src.canvas.rootCanvas.transform);
            _text.name = "valheimmcp_agent_status";
            var rt = _text.rectTransform;
            rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0.5f, 1f);
            rt.sizeDelta = Size;
            rt.anchoredPosition = new Vector2(0f, -TopMargin);
            _text.enableAutoSizing = false;
            _text.fontSize = src.fontSize * FontScale;
            _text.alignment = TextAlignmentOptions.Top;
            _text.overflowMode = TextOverflowModes.Overflow;
            // MessageHud fades its centre text out to alpha 0; the clone starts fully shown.
            _text.canvasRenderer.SetAlpha(1f);
            _text.CrossFadeAlpha(1f, 0f, true);
            return true;
        }
    }

    internal static partial class Actions
    {
        // End line of the last top-level job, set by Finish and taken by StatusLine. Guarded by Gate.
        private static string _endStatus;

        /// <summary>
        ///     The running job's status line, or null when the slot is free; <paramref name="ended" />
        ///     is the end line of a job that stopped since the last call, else null. MUST be
        ///     called on the main thread (plant names are localized).
        /// </summary>
        public static string StatusLine(out string ended)
        {
            lock (Gate)
            {
                ended = _endStatus;
                _endStatus = null;
                return _current == null ? null : Lang.T("Agent: ", "Agente: ") + Doing(_current);
            }
        }

        // " of " between a count and its total.
        private static string Of => Lang.T(" of ", " de ");

        // Caller holds Gate.
        private static string Doing(Job job)
        {
            switch (job)
            {
                case MoveJob move:
                    if (move.ReplanReason != null) return Lang.T("finding a new path to ", "buscando un nuevo camino a ") + MoveLabel(move);
                    var running = move.Player != null && move.Player.IsRunning();
                    return (running ? Lang.T("running to ", "corriendo hacia ") : Lang.T("walking to ", "caminando hacia ")) + MoveLabel(move) +
                           (float.IsNaN(move.Distance) ? "" : ", " + I(move.Distance) + " m");
                case SwingJob swing:
                    return Lang.T("swinging ", "golpeando ") + Math.Min(swing.Started + 1, swing.Requested) + Of + swing.Requested;
                case PlantJob plant:
                    if (plant.Plan == null) return Lang.T("getting ready to plant", "preparándose para plantar");
                    var name = Localization.instance != null
                        ? Localization.instance.Localize(plant.Plan.Piece.m_name)
                        : plant.Plan.PieceName;
                    var total = plant.Plan.Targets.Count;
                    return Lang.T("planting ", "plantando ") + Math.Min(plant.Index + 1, total) + Of + total + " " + name;
                case TransferJob _:
                    return Lang.T("moving items between containers", "moviendo objetos entre contenedores");
                case StationJob station:
                    return (station.Collect ? Lang.T("collecting from ", "recogiendo de ") : Lang.T("feeding ", "alimentando ")) +
                           (station.Root != null ? Interaction.PrefabOf(station.Root) : Lang.T("a station", "una estación")) +
                           (station.Collect ? "" : ", " + station.Presses + Of + station.Amount);
                case LoadJob load:
                    return Lang.T("loading ", "cargando ") + (load.ItemName ?? load.Item) +
                           (load.StationName != null ? Lang.T(" into the ", " en ") + load.StationName + " " + load.Input : "") +
                           (load.Transfer != null ? Lang.T(", taking it from a chest", ", sacándolo de un cofre") : ", " + load.Loaded + Lang.T(" loaded", " cargados"));
                case StoreJob store:
                    if (store.Plans == null || store.Index >= store.Plans.Count) return Lang.T("storing items", "guardando objetos");
                    return Lang.T("storing ", "guardando ") + store.Plans[store.Index].Name +
                           (store.Plans.Count > 1 ? ", " + (store.Index + 1) + Of + store.Plans.Count : "");
                case PieceJob piece:
                    return (piece.Repair ? Lang.T("repairing ", "reparando ") : Lang.T("removing ", "quitando ")) +
                           (piece.Root != null ? Interaction.PrefabOf(piece.Root) : Lang.T("a piece", "una pieza"));
                case CraftJob craft:
                    return (craft.Upgrade ? Lang.T("upgrading ", "mejorando ") : Lang.T("crafting ", "fabricando ")) + (craft.Recipe != null ? craft.Recipe.m_item.name : craft.Item) +
                           (craft.Upgrade ? "" : ", " + Math.Min(craft.Crafted + 1, craft.Count) + Of + craft.Count);
                case BuildJob build:
                    return (build.Request.DryRun ? Lang.T("checking ", "revisando ") : Lang.T("building ", "construyendo ")) + build.Request.Piece + " " +
                           Math.Min(build.Index + 1, build.Request.Targets.Count) + Of + build.Request.Targets.Count;
                case PortalJob portal:
                    return portal.Step >= PortalStep.WaitStart
                        ? Lang.T("travelling through portal ", "viajando por el portal ") + (portal.Tag ?? "")
                        : Lang.T("walking into portal ", "entrando al portal ") + (portal.Tag ?? "");
                case ControlJob control:
                    return control.Action == "attack" || control.Action == "secondary" ? Lang.T("holding the attack", "manteniendo el ataque")
                        : control.Action == "block" ? Lang.T("blocking", "bloqueando") : control.Action;
                case HarvestJob harvest:
                    return harvest.Targets.Count == 0
                        ? Lang.T("looking for things to harvest", "buscando qué cosechar")
                        : Lang.T("harvesting ", "cosechando ") + Math.Min(harvest.Index + 1, harvest.Targets.Count) + Of + harvest.Targets.Count;
                default:
                    return Lang.T("busy", "ocupado");
            }
        }

        // Caller holds Gate. Thread-agnostic: Finish also runs on the HTTP thread (Cancel).
        private static string Ended(Job job)
        {
            string why;
            switch (job.Stopped)
            {
                case "human_input": why = Lang.T("cancelled by you", "cancelado por ti"); break;
                case "cancelled": why = Lang.T("cancelled by the agent", "cancelado por el agente"); break;
                case "timeout": why = Lang.T("timed out", "se acabó el tiempo"); break;
                case "path_end": why = Lang.T("path ended short of the target", "el camino terminó antes del destino"); break;
                case "blocked": why = Lang.T("blocked by ", "bloqueado por ") + (job as MoveJob)?.Path?.Blocker?.Name; break;
                case "error": why = "error: " + ((job as PlantJob)?.Error ?? Lang.T("unknown", "desconocido")); break;
                default: why = job.Stopped != null ? Lang.Reason(job.Stopped) : Lang.T("stopped", "detenido"); break;
            }
            if (job is PlantJob plant && plant.Plan != null)
            {
                var planted = plant.Plan.Targets.FindAll(t => t.Result == "planted").Count;
                why += ", " + planted + Of + plant.Plan.Targets.Count + Lang.T(" planted", " plantadas");
            }
            return Lang.T("Agent: ", "Agente: ") + why;
        }

        private static string MoveLabel(MoveJob job)
        {
            return job.Label ?? I(job.Target.x) + ", " + I(job.Target.z);
        }

        private static string I(float v)
        {
            return v.ToString("0", CultureInfo.InvariantCulture);
        }
    }
}
