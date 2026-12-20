using System;
using System.Collections.Generic;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace WpfAppWebExt {
    /// <summary>
    /// PID のマスク表示および JSON / ログ文字列のサニタイズを一元管理する。
    /// </summary>
    internal static partial class PidMaskingHelper {
        private static readonly JsonSerializerOptions IndentedJsonOptions = new() {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        /// <summary>
        /// PID を末尾4桁残しのマスク表記（例: ****5678）へ変換する。
        /// 4桁以下の場合は平文露出を防ぐためすべてマスクする。
        /// </summary>
        public static string MaskPid(string? pid) {
            if (string.IsNullOrEmpty(pid)) {
                return string.Empty;
            }

            if (pid.Length <= 4) {
                return "****";
            }

            return "****" + pid[^4..];
        }

        /// <summary>
        /// JSON 文字列内の "pid" プロパティ値を再帰的にマスクし、整形済み JSON を返す。
        /// JSON として解析できない場合は正規表現フォールバックでマスクする。
        /// </summary>
        public static string MaskJsonPayload(string? json) {
            if (string.IsNullOrWhiteSpace(json)) {
                return string.Empty;
            }

            try {
                JsonNode? node = JsonNode.Parse(json);
                if (node == null) {
                    return string.Empty;
                }

                MaskNodeRecursive(node);
                return node.ToJsonString(IndentedJsonOptions);
            } catch {
                return PidJsonPattern().Replace(json, m => $"{m.Groups["prefix"].Value}{MaskPid(m.Groups["val"].Value)}{m.Groups["suffix"].Value}");
            }
        }

        /// <summary>
        /// エラーログ出力前に PID 値および "pid":"..." パターンを確実に除去・マスクする。
        /// </summary>
        public static string SanitizeForErrorLog(string? text, string? knownPid = null) {
            if (string.IsNullOrEmpty(text)) {
                return string.Empty;
            }

            string sanitized = text;
            if (!string.IsNullOrEmpty(knownPid)) {
                sanitized = sanitized.Replace(knownPid, "[REDACTED_PID]", StringComparison.Ordinal);
            }

            sanitized = PidJsonPattern().Replace(sanitized, "${prefix}[REDACTED_PID]${suffix}");
            sanitized = PidInlinePattern().Replace(sanitized, "${prefix}[REDACTED_PID]");
            return sanitized;
        }

        private static void MaskNodeRecursive(JsonNode node) {
            if (node is JsonObject obj) {
                var keys = new List<string>();
                foreach (var kv in obj) {
                    keys.Add(kv.Key);
                }

                foreach (var key in keys) {
                    JsonNode? child = obj[key];
                    if (child == null) {
                        continue;
                    }

                    if (string.Equals(key, "pid", StringComparison.OrdinalIgnoreCase) && child is JsonValue val) {
                        if (val.TryGetValue<string>(out var pidStr)) {
                            obj[key] = MaskPid(pidStr);
                        } else {
                            obj[key] = "****";
                        }
                    } else {
                        MaskNodeRecursive(child);
                    }
                }
            } else if (node is JsonArray arr) {
                foreach (var item in arr) {
                    if (item != null) {
                        MaskNodeRecursive(item);
                    }
                }
            }
        }

        [GeneratedRegex(@"(?<prefix>""pid""\s*:\s*"")(?<val>[^""]*)(?<suffix>"")", RegexOptions.IgnoreCase)]
        private static partial Regex PidJsonPattern();

        [GeneratedRegex(@"(?<prefix>\bPID\s*[:=]\s*)[A-Za-z0-9\-_]+", RegexOptions.IgnoreCase)]
        private static partial Regex PidInlinePattern();
    }
}
