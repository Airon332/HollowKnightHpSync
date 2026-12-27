using System;
using System.Collections.Generic;

namespace HpSync {
    /// <summary>
    /// Name-based heuristics for the optional "BossesAndLarge" and "BossesOnly" scopes.
    /// HKMP v2.4.3 does not expose an enemy-type registry, so names of the enemy's
    /// HealthManager GameObject (and its hierarchy path) are matched case-insensitively.
    /// Anything not listed is still synced in "BossesAndLarge" when its observed HP reaches
    /// HpSyncConfig.LargeHpThreshold. Users can add custom substrings via ExtraSyncedNames.
    /// </summary>
    public static class BossTypes {
        private static readonly string[] BossTokens = new string[] {
            // Boss and mini-boss names as they commonly appear on scene objects.
            "false knight",
            "gruz mother",
            "mawlek",
            "massive moss charger",
            "moss charger",
            "gorgeous husk",
            "oblobble",
            "mantis petra",
            "hive guardian",
            "shrumal ogre",
            "mawlurk",
            "heavy fool",
            "sisters of battle",
            "battle sisters",
            "nightmare king",
            "hornet",
            "mantis lord",
            "soul master",
            "soul tyrant",
            "soul warrior",
            "mage lord",
            "black knight",
            "jar collector",
            "watcher knight",
            "collector",
            "dung defender",
            "white defender",
            "flukemarm",
            "fluke marm",
            "broken vessel",
            "lost kin",
            "crystal guardian",
            "enraged guardian",
            "nosk",
            "mimic spider",
            "infected knight",
            "hk prime",
            "uumuu",
            "hive knight",
            "traitor lord",
            "vengefly king",
            "grimm",
            "hollow knight",
            "pure vessel",
            "radiance",
            "grey prince",
            "failed champion",
            "god tamer",
            "tamer",
            "paintmaster",
            "nailmaster",
            "sheo",
            "mato",
            "oro",
            "sly",
            "xero",
            "gorb",
            "elder hu",
            "galien",
            "markoth",
            "marmu",
            "no eyes",
            "noeyes",
            "revek",
            "boss"
        };

        private static readonly string[] LargeTokens = new string[] {
            // Notable large enemies that are not bosses.
            "gorgeous husk",
            "husk sentry",
            "heavy sentry",
            "heavy fool",
            "winged sentry",
            "husk guard",
            "great hopper",
            "moss knight",
            "moss charger",
            "mantis petra",
            "hive guardian",
            "oblobble",
            "shrumal ogre",
            "mawlurk"
        };

        private static readonly HashSet<string> ExactNames = new HashSet<string>(StringComparer.Ordinal) {
            "hk", "nkg", "pv", "absrad", "fk"
        };

        // Ambient, scenery or inert objects with a HealthManager that should never take
        // part in movement/FSM synchronization (they still follow the normal HP scope).
        private static readonly HashSet<string> PassiveExactNames = new HashSet<string>(StringComparer.Ordinal) {
            "mender bug",
            "prayer slug",
            "blocker",
            "egg sac",
            "pigeon",
            "jellyfish baby inert"
        };

        private static string Normalize(string value) {
            if (string.IsNullOrEmpty(value)) {
                return string.Empty;
            }
            char[] chars = value.ToLowerInvariant().ToCharArray();
            for (int i = 0; i < chars.Length; i++) {
                if (chars[i] == '_' || chars[i] == '-' || chars[i] == '.') {
                    chars[i] = ' ';
                }
            }
            return new string(chars);
        }

        private static bool ContainsAny(string text, string[] tokens) {
            for (int i = 0; i < tokens.Length; i++) {
                string token = tokens[i];
                int at = text.IndexOf(token, StringComparison.Ordinal);
                while (at >= 0) {
                    // Short names ("oro", "sly", "mato") would otherwise match inside
                    // unrelated words such as "tomato".
                    int end = at + token.Length;
                    if (token.Length > 4 ||
                        ((at == 0 || !char.IsLetter(text[at - 1])) &&
                         (end == text.Length || !char.IsLetter(text[end])))) {
                        return true;
                    }
                    at = text.IndexOf(token, at + 1, StringComparison.Ordinal);
                }
            }
            return false;
        }

        public static bool IsBoss(string nameOrPath) {
            string text = Normalize(nameOrPath);
            if (text.Length == 0) {
                return false;
            }
            if (ExactNames.Contains(text.Trim())) {
                return true;
            }
            return ContainsAny(text, BossTokens);
        }

        public static bool IsLarge(string nameOrPath) {
            string text = Normalize(nameOrPath);
            if (text.Length == 0) {
                return false;
            }
            return ContainsAny(text, LargeTokens);
        }

        public static bool IsKnownBossOrLarge(string nameOrPath) {
            return IsBoss(nameOrPath) || IsLarge(nameOrPath);
        }

        private static string StripCloneSuffix(string value) {
            string result = value.Trim();
            if (result.Length > 3 && result[result.Length - 1] == ')') {
                int open = result.LastIndexOf('(');
                if (open > 0) {
                    string inside = result.Substring(open + 1, result.Length - open - 2).Trim();
                    if (inside.Length > 0) {
                        bool digits = true;
                        for (int i = 0; i < inside.Length; i++) {
                            if (inside[i] < '0' || inside[i] > '9') {
                                digits = false;
                                break;
                            }
                        }
                        if (digits) {
                            result = result.Substring(0, open).Trim();
                        }
                    }
                }
            }
            return result;
        }

        private static bool IsPositiveIntegerSuffix(string value) {
            if (string.IsNullOrEmpty(value)) {
                return false;
            }
            bool sawDigit = false;
            for (int i = 0; i < value.Length; i++) {
                char c = value[i];
                if (c >= '0' && c <= '9') {
                    sawDigit = true;
                } else if (c != ' ') {
                    return false;
                }
            }
            return sawDigit;
        }

        public static bool IsPassiveEnemy(string name) {
            string text = Normalize(name);
            if (text.Length == 0) {
                return false;
            }
            string baseName = StripCloneSuffix(text);
            if (PassiveExactNames.Contains(baseName)) {
                return true;
            }
            // "Blocker 1", "Blocker 2": arena blockers without damage or AI.
            if (baseName.StartsWith("blocker ", StringComparison.Ordinal) &&
                IsPositiveIntegerSuffix(baseName.Substring(8))) {
                return true;
            }
            // fluke_baby_01/_02/_03: inert visual fluke babies.
            if (baseName.StartsWith("fluke baby ", StringComparison.Ordinal)) {
                return true;
            }
            return false;
        }
    }
}
