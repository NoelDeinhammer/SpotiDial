using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace SpotifyVolumeKnob
{
    public sealed class ChangelogEntry
    {
        public string Tag;
        public string VersionText;
        public string DateText;
        public string Title;
        public string ReleaseUrl;
        public string[] Highlights;
        public bool IsCurrent;
        public bool IsIncoming;
    }

    /// <summary>
    /// Built-in offline changelog history covering every SpotiDial / Spotify Volume Knob release,
    /// plus markdown highlight extraction for incoming GitHub Releases updates.
    /// </summary>
    public static class ChangelogData
    {
        public const string AllReleasesUrl = "https://github.com/" + AppUpdater.RepoOwner + "/" + AppUpdater.RepoName + "/releases";

        public static string ReleaseUrlForTag(string tag)
        {
            if (string.IsNullOrEmpty(tag)) return AllReleasesUrl;
            return "https://github.com/" + AppUpdater.RepoOwner + "/" + AppUpdater.RepoName + "/releases/tag/" + tag;
        }

        public static ChangelogEntry CreateFromUpdate(UpdateInfo info)
        {
            ChangelogEntry e = new ChangelogEntry();
            e.Tag = (info != null && !string.IsNullOrEmpty(info.Tag)) ? info.Tag : ("v" + (info != null ? info.VersionText : AppUpdater.CurrentVersionText));
            e.VersionText = (info != null && !string.IsNullOrEmpty(info.VersionText)) ? info.VersionText : e.Tag.TrimStart('v', 'V');
            e.DateText = DateTime.Now.ToString("yyyy-MM-dd");
            e.Title = "SpotiDial " + e.Tag;
            e.ReleaseUrl = (info != null && !string.IsNullOrEmpty(info.ReleaseUrl)) ? info.ReleaseUrl : ReleaseUrlForTag(e.Tag);
            e.IsIncoming = true;

            string[] parsed = ParseImportantFeatures(info != null ? info.ReleaseNotes : null, 5);
            if (parsed.Length == 0)
            {
                parsed = new string[] { Lang.T("cl.fallback.note") };
            }
            e.Highlights = parsed;
            return e;
        }

        /// <summary>
        /// Extracts up to maxItems concise feature bullets from a GitHub release markdown body,
        /// skipping Bug Fixes / Portable Download / SHA-256 checksum sections so the popup stays scannable.
        /// </summary>
        public static string[] ParseImportantFeatures(string markdown, int maxItems)
        {
            if (string.IsNullOrEmpty(markdown) || maxItems <= 0) return new string[0];

            List<string> primary = new List<string>();
            List<string> fallback = new List<string>();
            bool inSkipSection = false;
            bool inFeatureSection = false;

            string[] lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string raw = lines[i].Trim();
                if (raw.Length == 0) continue;

                if (raw.StartsWith("#"))
                {
                    string h = raw.TrimStart('#').Trim().ToLowerInvariant();
                    if (h.Contains("download") || h.Contains("bug") || h.Contains("fix") || h.Contains("checksum") || h.Contains("sha"))
                    {
                        inSkipSection = true;
                        inFeatureSection = false;
                    }
                    else if (h.Contains("what's new") || h.Contains("feature") || h.Contains("highlight") || h.Contains("neu"))
                    {
                        inSkipSection = false;
                        inFeatureSection = true;
                    }
                    else
                    {
                        inSkipSection = false;
                        inFeatureSection = false;
                    }
                    continue;
                }

                if (inSkipSection) continue;

                string bullet = null;
                if (raw.StartsWith("- ") || raw.StartsWith("* ")) bullet = raw.Substring(2).Trim();
                else if (raw.StartsWith("• ")) bullet = raw.Substring(2).Trim();

                if (string.IsNullOrEmpty(bullet)) continue;
                string lower = bullet.ToLowerInvariant();
                if (lower.Contains("sha-256") || lower.Contains("sha256") || lower.Contains(".gitignore") ||
                    lower.StartsWith("download ") || lower.Contains("version.json"))
                {
                    continue;
                }

                string clean = CleanMarkdown(bullet);
                if (clean.Length < 4) continue;
                if (clean.Length > 135) clean = clean.Substring(0, 132).TrimEnd() + "…";

                if (inFeatureSection) primary.Add(clean);
                else fallback.Add(clean);

                if (primary.Count >= maxItems) break;
            }

            List<string> chosen = primary.Count > 0 ? primary : fallback;
            if (chosen.Count > maxItems) chosen.RemoveRange(maxItems, chosen.Count - maxItems);
            return chosen.ToArray();
        }

        private static string CleanMarkdown(string s)
        {
            // Convert markdown links [text](url) -> text
            s = Regex.Replace(s, "\\[([^\\]]+)\\]\\([^)]+\\)", "$1");
            // Strip bold/italic/code markers
            s = s.Replace("**", "").Replace("__", "").Replace("`", "");
            s = Regex.Replace(s, "(?<!\\w)\\*([^*]+)\\*(?!\\w)", "$1");
            s = Regex.Replace(s, "\\s+", " ").Trim();
            // Shorten trailing parenthetical explanations if very long so bullets stay crisp
            return s;
        }

        public static List<ChangelogEntry> GetBuiltInHistory()
        {
            bool de = (Lang.Current == "de");
            Version curVer = AppUpdater.CurrentVersion;
            List<ChangelogEntry> list = new List<ChangelogEntry>();

            Add(list, "v3.0.0", "2026-12-20",
                de ? "Redesign, 4 Schriften, Changelog-Tabs & Vinyl-Swap" : "Redesign, 4 Fonts, Changelog Tabs & Vinyl Swap",
                de ? new string[]
                {
                    "Neues mattes Graphite-UI (4 Tabs) & eigenes Tray-Menü",
                    "4 wechselbare Schriften (Space Grotesk, Doto Rounded, Oxanium, Unbounded)",
                    "Temporäre Tabs: Changelog (Timeline) & Was ist neu beim Updaten",
                    "Vinyl-Skip-Animation (Tonarm ab/auf + altes/neues Cover) & Extra-Buttons",
                    "Bis zu -84% CPU & -68% RAM durch dynamische FPS & Caching"
                } : new string[]
                {
                    "Matte graphite Settings redesign (4 tabs) & custom Tray Menu",
                    "4 switchable fonts (Space Grotesk, Doto Rounded, Oxanium, Unbounded)",
                    "Temporary Changelog timeline & What's new update showcase tabs",
                    "Mechanical Vinyl skip swap animation (arm off/on + covers) & extra buttons",
                    "Up to -84% CPU & -68% RAM via dynamic FPS & render caching"
                }, curVer);

            Add(list, "v2.11.0", "2026-12-20",
                de ? "Audio-reaktiver EQ, Welle & Immer-An" : "Audio-reactive EQ, Wave & Always-on",
                de ? new string[]
                {
                    "Toggle \"Overlay immer anzeigen\" (0% CPU wenn pausiert)",
                    "Schärferes natives Windows-ClearType & fette Abschnitts-Header",
                    "Audio-reaktives 24-Band-EQ & flüssige Doppel-Welle (WASAPI-FFT)",
                    "Audio-Empfindlichkeit (50–300%) & direktes Drag-to-Seek/Volume"
                } : new string[]
                {
                    "Keep overlay visible toggle (near-0% CPU when paused)",
                    "Sharper native Windows ClearType text & bold section headers",
                    "Audio-reactive 24-band EQ & smooth dual-ribbon Wave (WASAPI FFT)",
                    "Audio sensitivity slider (50–300%) & direct drag-to-seek/volume"
                }, curVer);

            Add(list, "v2.10.0", "2026-12-19",
                de ? "Steuerung, Fortschritt, Presets & weiche Fades" : "Controls, Progress Bar, Presets & Smooth Fades",
                de ? new string[]
                {
                    "Weiche Lautstärke-Übergänge bei Preset-Sprüngen (VolumeFader)",
                    "Wiedergabe-Buttons & Song-Fortschrittsbalken (Aus / Hover / Immer)",
                    "Eigene Presets (Strg+1..4) mit Schritt-Reglern & Direkteingabe",
                    "Eigener Lautstärke-Schritt (1–50%) & Cover-Farbe am Tray-Icon"
                } : new string[]
                {
                    "Smooth cubic ease-out volume fade transitions on preset jumps",
                    "Playback controls & live song progress bar (Off / Hover / Always)",
                    "Custom volume presets (Ctrl+1..4) with steppers & direct typing",
                    "Custom volume step (1–50%) & cover color synced to tray icon"
                }, curVer);

            Add(list, "v2.9.0", "2026-12-19",
                de ? "Auto-Pause/Resume bei 0% & Einstellungs-Fix" : "Auto-Pause/Resume at 0% & Settings Fix",
                de ? new string[]
                {
                    "Automatisches Fortsetzen beim Hochdrehen ab 0%",
                    "Atomares Speichern + Backup verhindert verlorene Einstellungen"
                } : new string[]
                {
                    "Auto-resume playback when turning volume up from 0%",
                    "Atomic saves, .bak backup & AppData mirror preserve settings on update"
                }, curVer);

            Add(list, "v2.8.0", "2026-12-19",
                de ? "Auto-Updater" : "Auto-Updater",
                de ? new string[]
                {
                    "Prüft beim Start & stündlich auf neue GitHub-Releases",
                    "Update-Button in der Seitenleiste mit Live-Fortschritt & SHA-256-Prüfung"
                } : new string[]
                {
                    "Checks GitHub Releases on startup and every hour",
                    "Sidebar Update button with live progress bar & SHA-256 verification"
                }, curVer);

            Add(list, "v2.7.0", "2026-12-19",
                de ? "SpotiDial — 6 Layouts & RAM-Optimierung" : "SpotiDial — 6 Layouts & Memory Overhaul",
                de ? new string[]
                {
                    "6 eigenständige Layouts (Cover, Kompakt, Rad, Vinyl, EQ, Welle)",
                    "120 FPS FramePacer, stream-sichtbar (Discord/OBS) & -78% RAM"
                } : new string[]
                {
                    "6 distinct overlay layouts (Cover, Compact, Dial, Vinyl, EQ, Wave)",
                    "High-res FramePacer, visible in Discord/OBS & -78% memory usage"
                }, curVer);

            Add(list, "v2.6.0", "2026-12-19",
                de ? "Archiviertes Release" : "Archived Release",
                de ? new string[]
                {
                    "Überarbeitete ruhige Smoked-Glass-Optik & schärfere Typografie"
                } : new string[]
                {
                    "Refined calm smoked-glass styling & pixel-grid-snapped typography"
                }, curVer);

            Add(list, "v2.5.0", "2026-12-19",
                de ? "Live-Glas beim Ziehen & Flyout-Menü" : "Live Drag Glass & Tray Flyout",
                de ? new string[]
                {
                    "Live-aktualisierender Glas-Hintergrund während des Ziehens",
                    "Neues Einstellungs-Flyout ohne Taskleisten-Eintrag"
                } : new string[]
                {
                    "Live-updating blurred glass backdrop atlas while dragging",
                    "Redesigned taskbar-free tray flyout settings window"
                }, curVer);

            Add(list, "v2.4.1", "2026-12-19",
                de ? "Mausrad-Bugfix" : "Mouse Wheel Stuck-Click Fix",
                de ? new string[]
                {
                    "Behebt blockierte Klicks bei schnellem Mittelklick via FIFO-Warteschlange"
                } : new string[]
                {
                    "Fixed stuck mouse buttons after rapid middle-clicking via FIFO replay"
                }, curVer);

            Add(list, "v2.4.0", "2026-12-19",
                de ? "Album-Cover & dynamische Farben" : "Album Art & Dynamic Cover Colors",
                de ? new string[]
                {
                    "Album-Cover, automatische Cover-Farbe & Overlay-Icon-Modi"
                } : new string[]
                {
                    "Added album cover art, dynamic color extraction & icon modes"
                }, curVer);

            Add(list, "v2.2.1", "2026-12-19",
                de ? "Legacy-Release (Quellcode + Portable)" : "Legacy Release (Source + Portable)",
                de ? new string[]
                {
                    "Letzter Legacy-Build als Spotify Volume Knob (portable ZIP)"
                } : new string[]
                {
                    "Last legacy Spotify Volume Knob build with source & portable ZIP"
                }, curVer);

            Add(list, "v2.2.0", "2026-12-19",
                de ? "Legacy-Release" : "Legacy Release",
                de ? new string[]
                {
                    "Frühe portable Spotify-Volume-Knob-Version (Hotkey + Lautstärkerad)"
                } : new string[]
                {
                    "Early portable Spotify Volume Knob build (hold hotkey + volume knob)"
                }, curVer);

            return list;
        }

        private static void Add(List<ChangelogEntry> list, string tag, string date, string title, string[] highlights, Version curVer)
        {
            ChangelogEntry e = new ChangelogEntry();
            e.Tag = tag;
            e.VersionText = tag.TrimStart('v', 'V');
            e.DateText = date;
            e.Title = title;
            e.ReleaseUrl = ReleaseUrlForTag(tag);
            e.Highlights = highlights;
            Version v = AppUpdater.ParseVersion(tag);
            e.IsCurrent = (v != null && curVer != null && v.Major == curVer.Major && v.Minor == curVer.Minor && v.Build == curVer.Build);
            list.Add(e);
        }

        /// <summary>
        /// Merges freshly fetched GitHub releases with the built-in history (deduplicated by tag,
        /// newest first) so any future releases appear automatically without losing curated offline notes.
        /// </summary>
        public static List<ChangelogEntry> MergeWithRemote(List<ChangelogEntry> builtIn, List<ChangelogEntry> remote)
        {
            if (remote == null || remote.Count == 0) return builtIn;
            Dictionary<string, ChangelogEntry> byTag = new Dictionary<string, ChangelogEntry>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < builtIn.Count; i++)
            {
                byTag[builtIn[i].Tag] = builtIn[i];
            }

            Version curVer = AppUpdater.CurrentVersion;
            for (int i = 0; i < remote.Count; i++)
            {
                ChangelogEntry r = remote[i];
                if (r == null || string.IsNullOrEmpty(r.Tag)) continue;
                if (!byTag.ContainsKey(r.Tag))
                {
                    Version v = AppUpdater.ParseVersion(r.Tag);
                    r.IsCurrent = (v != null && v.Major == curVer.Major && v.Minor == curVer.Minor && v.Build == curVer.Build);
                    byTag[r.Tag] = r;
                }
                else
                {
                    // Update release URL / date from live GitHub metadata if missing
                    ChangelogEntry existing = byTag[r.Tag];
                    if (string.IsNullOrEmpty(existing.ReleaseUrl) && !string.IsNullOrEmpty(r.ReleaseUrl))
                        existing.ReleaseUrl = r.ReleaseUrl;
                }
            }

            List<ChangelogEntry> merged = new List<ChangelogEntry>(byTag.Values);
            merged.Sort(delegate(ChangelogEntry a, ChangelogEntry b)
            {
                Version va = AppUpdater.ParseVersion(a.Tag) ?? new Version(0, 0, 0);
                Version vb = AppUpdater.ParseVersion(b.Tag) ?? new Version(0, 0, 0);
                return vb.CompareTo(va);
            });
            return merged;
        }
    }
}
