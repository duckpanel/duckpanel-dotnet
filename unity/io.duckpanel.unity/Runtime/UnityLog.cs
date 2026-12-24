using System;
using System.Collections.Generic;
using UnityEngine;

namespace Duckpanel.Unity
{
    internal sealed class UnityLog
    {
        private readonly DuckpanelClient client;

        internal UnityLog(DuckpanelClient client) => this.client = client;

        internal void Handle(string condition, string stack, LogType kind)
        {
            condition ??= "";
            if (client.LogsEnabled)
            {
                client.RecordLog(condition);
                if (!string.IsNullOrEmpty(stack) && kind is LogType.Exception or LogType.Error or LogType.Assert)
                {
                    foreach (var line in stack.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                        client.RecordLog(line);
                }
            }
            if (!client.ErrorsEnabled) return;

            bool console = kind != LogType.Exception;
            if (console && (!client.ConsoleEnabled || (kind != LogType.Error && kind != LogType.Warning)))
                return;

            int separator = console ? -1 : condition.IndexOf(':');
            string name = separator > 0 ? condition.Substring(0, separator).Trim() : condition.Trim();
            if (!console && (name is "System.OperationCanceledException" or "OperationCanceledException"
                or "System.Threading.Tasks.TaskCanceledException" or "TaskCanceledException"))
                return;
            string type = separator > 0 ? name : kind.ToString();
            string message = separator > 0 ? condition.Substring(separator + 1).TrimStart() : condition;
            client.CaptureLog(type, message, Frames(stack ?? ""), console);
        }

        private static List<object> Frames(string stack)
        {
            var frames = new List<object>();
            foreach (var raw in stack.Split('\n'))
            {
                var text = raw.Trim();
                int args = text.IndexOf('(');
                var function = args < 0 ? text : text.Substring(0, args).TrimEnd();
                if (function.Length == 0) continue;
                bool app = !function.StartsWith("Duckpanel.", StringComparison.Ordinal)
                    && !function.StartsWith("UnityEngine.", StringComparison.Ordinal)
                    && !function.StartsWith("UnityEditor.", StringComparison.Ordinal)
                    && !function.StartsWith("System.", StringComparison.Ordinal);
                if (!app && frames.Count == 0) continue;

                var frame = new Dictionary<string, object> { ["function"] = function };
                int at = text.LastIndexOf("(at ", StringComparison.Ordinal);
                int colon = text.LastIndexOf(':');
                if (at >= 0 && colon > at + 4 && text.EndsWith(")", StringComparison.Ordinal))
                {
                    frame["file"] = text.Substring(at + 4, colon - at - 4);
                    if (int.TryParse(text.Substring(colon + 1, text.Length - colon - 2), out int line) && line > 0)
                        frame["line"] = line;
                }
                frame["in_app"] = app;
                frames.Add(frame);
                if (frames.Count == 100) break;
            }
            return frames;
        }
    }
}
