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
            bool console = kind != LogType.Exception;
            if (console && (!client.ConsoleEnabled || (kind != LogType.Error && kind != LogType.Warning)))
                return;

            condition ??= "";
            int separator = console ? -1 : condition.IndexOf(':');
            string type = separator > 0 ? condition.Substring(0, separator).Trim() : kind.ToString();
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

                string file = "";
                int line = 0;
                int at = text.LastIndexOf("(at ", StringComparison.Ordinal);
                int colon = text.LastIndexOf(':');
                if (at >= 0 && colon > at + 4 && text.EndsWith(")", StringComparison.Ordinal))
                {
                    file = text.Substring(at + 4, colon - at - 4);
                    int.TryParse(text.Substring(colon + 1, text.Length - colon - 2), out line);
                }
                frames.Add(new Dictionary<string, object>
                {
                    ["function"] = function, ["file"] = file, ["line"] = line,
                    ["column"] = 0, ["in_app"] = app
                });
                if (frames.Count == 100) break;
            }
            return frames;
        }
    }
}
