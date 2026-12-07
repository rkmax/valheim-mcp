namespace ValheimMCP
{
    /// <summary>
    ///     Picks the English or Spanish text each time it is shown to the player, from the game's
    ///     current language. Only for on-screen text: what the tools return to the AI client stays English.
    /// </summary>
    internal static class Lang
    {
        public static string T(string en, string es)
        {
            return Localization.instance?.GetSelectedLanguage() == "Spanish" ? es : en;
        }

        /// <summary>A snake_case reason code as the HUD shows it.</summary>
        public static string Reason(string reason)
        {
            switch (reason)
            {
                case "in_dungeon": return T("in a dungeon", "en una mazmorra");
                case "not_on_ground": return T("not on ground", "no estás en el suelo");
                case "swimming": return T("swimming", "nadando");
                case "navmesh_not_ready": return T("navmesh not ready", "malla de navegación no lista");
                case "no_ground_navmesh": return T("no ground navmesh", "sin malla de navegación en el suelo");
                case "engine_mismatch": return T("engine mismatch", "motor incompatible");
                case "no_check": return T("no check", "sin comprobación");
                case "not_in_game": return T("not in game", "fuera del juego");
                case "error": return T("error", "error");
                case "timeout": return T("timeout", "tiempo agotado");
                case "graph_incomplete": return T("graph incomplete", "grafo incompleto");
                case "graph_too_large": return T("graph too large", "grafo demasiado grande");
                case "spot_not_on_navmesh": return T("spot not on navmesh", "punto fuera de la malla de navegación");
                case "model_missed_path": return T("model missed path", "el modelo no vio un camino");
                case "arrived": return T("arrived", "llegó");
                case "done": return T("done", "listo");
                case "completed": return T("completed", "completado");
                case "dead": return T("dead", "muerto");
                case "stuck": return T("stuck", "atascado");
                case "no_stamina": return T("no stamina", "sin aguante");
                case "tool_broken": return T("tool broken", "herramienta rota");
                case "out_of_seeds": return T("out of seeds", "sin semillas");
                case "no_weapon": return T("no weapon", "sin arma");
                case "no_teleport": return T("no teleport", "no se puede teletransportar");
                case "load_timeout": return T("load timeout", "tiempo de carga agotado");
                case "input_blocked": return T("input blocked", "entrada bloqueada");
                case "not_found": return T("not found", "no encontrado");
                case "confirmed": return T("confirmed", "confirmado");
                default: return reason.Replace('_', ' ');
            }
        }
    }
}
