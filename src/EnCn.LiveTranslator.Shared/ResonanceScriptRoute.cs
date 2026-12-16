#nullable disable
using System;
using System.Collections.Generic;

namespace EnCn.LiveTranslator.Shared
{
    internal sealed class ResonanceRouteLine
    {
        internal int Index;
        internal string Text, Speaker;
    }

    // Whitelisted presentation commands from the inspected 0.38 command registry.
    // Never execute a game command, condition, callback or resource load to predict.
    internal sealed class ResonanceScriptRoute
    {
        private static readonly string[] PresentationPrefixes = {
            "show_panel:", "pan:", "пан:", "portrait:", "emoji:", "camera ", "anim_cg:", "wait:",
            "splatter:", "fog:", "shake_text", "shake_dir:", "shake", "heartbeat", "vignette", "flash",
            "фон:", "background:", "bg:", "video_bg:", "видео_фон:", "видеофон:", "video:",
            "play_video:", "проиграть_видео:", "видео:", "bg_cycle:", "play music ",
            "play sound_loop ", "play sound ", "play voice ", "play ambient " };
        private static readonly HashSet<string> PresentationExact = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "clear_panels", "clear_pan", "clear_portraits", "stop heartbeat", "stop bg_cycle", "stop shake_text",
            "stop shake", "stop music now", "stop music", "stop voice", "stop sound", "stop ambient", "hide", "show_stats", "hide_stats" };
        private readonly string[] _lines;
        private readonly HashSet<string> _speakers;
        private readonly HashSet<string> _exact;
        private readonly string[] _prefixes;
        private readonly HashSet<int> _visited = new HashSet<int>();
        private int _position;
        internal string Reason { get; private set; } = "";
        internal bool CanContinue { get; private set; } = true;

        internal ResonanceScriptRoute(string[] lines, int afterIndex, IEnumerable<string> speakers,
            IEnumerable<string> exactCommands, IEnumerable<string> prefixCommands)
        {
            _lines = (string[])lines.Clone(); _position = afterIndex + 1;
            _speakers = new HashSet<string>(speakers, StringComparer.Ordinal);
            _exact = new HashSet<string>(exactCommands, StringComparer.OrdinalIgnoreCase);
            _prefixes = new List<string>(prefixCommands).ToArray();
        }

        internal List<ResonanceRouteLine> ReadPage(int limit = 30, Func<ResonanceRouteLine, bool> admit = null)
        {
            var result = new List<ResonanceRouteLine>();
            var bytes = 0;
            if (!CanContinue) return result;
            for (var steps = 0; _position < _lines.Length && result.Count < Math.Min(Math.Max(limit, 1), 120); steps++)
            {
                if (steps >= 256 || _visited.Count >= 8192) { Stop("traversal_limit"); break; }
                var index = _position++;
                if (!_visited.Add(index)) { Stop("cycle"); break; }
                var line = _lines[index].Trim().Trim('\ufeff', '\u200b');
                if (line.Length == 0 || line.StartsWith("//", StringComparison.Ordinal) || line.StartsWith(":", StringComparison.Ordinal)) continue;
                if (line.IndexOf('[') >= 0 || line.IndexOf("->", StringComparison.Ordinal) >= 0)
                { Stop("dynamic_or_branch"); break; }
                if (_exact.Contains(line))
                { if (PresentationExact.Contains(line)) continue; Stop("state_command"); break; }
                var command = false;
                foreach (var prefix in _prefixes)
                    if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) { command = true; break; }
                if (command)
                {
                    var presentation = false;
                    foreach (var prefix in PresentationPrefixes)
                        if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) { presentation = true; break; }
                    if (presentation) continue;
                    Stop("branch_or_state_command"); break;
                }
                var colon = line.IndexOf(':');
                var speaker = colon > 0 ? line.Substring(0, colon).Trim() : "";
                if (_speakers.Contains(speaker)) line = line.Substring(colon + 1).Trim();
                else if (colon > 0) { Stop("unknown_prefix"); break; }
                else speaker = "";
                if (line.Length == 0 || line.Length > 8000 || line.IndexOf('\0') >= 0) { Stop("invalid_line"); break; }
                var lineBytes = System.Text.Encoding.UTF8.GetByteCount(line);
                if (bytes + lineBytes > 36000) { _position--; _visited.Remove(index); break; }
                var item = new ResonanceRouteLine { Index = index, Text = line, Speaker = speaker };
                if (admit != null && !admit(item))
                {
                    if (result.Count == 0) Stop("message_limit");
                    else { _position--; _visited.Remove(index); }
                    break;
                }
                bytes += lineBytes;
                result.Add(item);
            }
            if (_position >= _lines.Length && CanContinue) Stop("script_end");
            return result;
        }

        private void Stop(string reason) { CanContinue = false; Reason = reason; }
    }
}
