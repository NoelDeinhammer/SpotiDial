using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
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

        public static string PendingWhatsNewPath
        {
            get
            {
                string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                string audialPath = Path.Combine(Path.Combine(appData, "Audial"), "pending_whatsnew.txt");
                if (File.Exists(audialPath)) return audialPath;
                string legacyPath = Path.Combine(Path.Combine(appData, "SpotiDial"), "pending_whatsnew.txt");
                if (File.Exists(legacyPath)) return legacyPath;
                return audialPath;
            }
        }

        public static void SavePendingUpdate(UpdateInfo info)
        {
            SavePendingUpdateTo(PendingWhatsNewPath, info);
        }

        internal static void SavePendingUpdateTo(string path, UpdateInfo info)
        {
            if (string.IsNullOrEmpty(path) || info == null) return;
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);

                StringBuilder sb = new StringBuilder();
                sb.Append("tag=").Append(EscapeValue(info.Tag)).Append('\n');
                sb.Append("version=").Append(EscapeValue(info.VersionText)).Append('\n');
                sb.Append("url=").Append(EscapeValue(info.ReleaseUrl)).Append('\n');
                sb.Append("notes=").Append(EscapeValue(info.ReleaseNotes)).Append('\n');

                string tmp = path + ".tmp";
                File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
            }
            catch { }
        }

        internal static ChangelogEntry ReadAndDeletePending(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            string raw = null;
            try
            {
                raw = File.ReadAllText(path, Encoding.UTF8);
            }
            catch { }
            finally
            {
                try { File.Delete(path); } catch { }
            }
            if (string.IsNullOrEmpty(raw)) return null;

            string tag = null;
            string ver = null;
            string url = null;
            string notes = null;
            string[] lines = raw.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line.Substring(0, eq).Trim().ToLowerInvariant();
                string val = UnescapeValue(line.Substring(eq + 1));
                if (key == "tag") tag = val;
                else if (key == "version") ver = val;
                else if (key == "url") url = val;
                else if (key == "notes") notes = val;
            }

            if (string.IsNullOrEmpty(tag) && string.IsNullOrEmpty(ver)) return null;

            UpdateInfo info = new UpdateInfo();
            info.Tag = !string.IsNullOrEmpty(tag) ? tag : ("v" + ver);
            info.VersionText = !string.IsNullOrEmpty(ver) ? ver : info.Tag.TrimStart('v', 'V');
            info.ReleaseUrl = url;
            info.ReleaseNotes = notes;

            ChangelogEntry e = CreateFromUpdate(info);
            e.IsIncoming = false;
            e.IsCurrent = true;
            return e;
        }

        public static ChangelogEntry ConsumePendingUpdate(out bool needsRemoteFetch)
        {
            ChangelogEntry pending = ReadAndDeletePending(PendingWhatsNewPath);
            if (pending != null)
            {
                string fallback = Lang.T("cl.fallback.note");
                needsRemoteFetch = (pending.Highlights == null || pending.Highlights.Length == 0 ||
                    (pending.Highlights.Length == 1 && pending.Highlights[0] == fallback));
                return pending;
            }

            // Fallback when upgrading from an older release that did not save pending_whatsnew.txt
            List<ChangelogEntry> builtIn = GetBuiltInHistory();
            for (int i = 0; i < builtIn.Count; i++)
            {
                if (builtIn[i].IsCurrent)
                {
                    needsRemoteFetch = false;
                    return builtIn[i];
                }
            }

            string curText = AppUpdater.CurrentVersionText;
            ChangelogEntry e = new ChangelogEntry();
            e.Tag = "v" + curText;
            e.VersionText = curText;
            e.DateText = DateTime.Now.ToString("yyyy-MM-dd");
            e.Title = "Audial " + e.Tag;
            e.ReleaseUrl = ReleaseUrlForTag(e.Tag);
            e.Highlights = new string[] { Lang.T("cl.fallback.note") };
            e.IsCurrent = true;
            e.IsIncoming = false;
            needsRemoteFetch = true;
            return e;
        }

        private static string EscapeValue(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            StringBuilder sb = new StringBuilder(s.Length + 8);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '\\') sb.Append("\\\\");
                else if (c == '\r') continue;
                else if (c == '\n') sb.Append("\\n");
                else sb.Append(c);
            }
            return sb.ToString();
        }

        private static string UnescapeValue(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            StringBuilder sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '\\' && i + 1 < s.Length)
                {
                    char next = s[i + 1];
                    if (next == 'n') { sb.Append('\n'); i++; continue; }
                    if (next == '\\') { sb.Append('\\'); i++; continue; }
                }
                sb.Append(c);
            }
            return sb.ToString();
        }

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
            e.Title = "Audial " + e.Tag;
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

            Add(list, "v3.5.1", "2026-12-25",
                de ? "Stiller Heart-, Shuffle- & Repeat-Fix (kein Spotify-Popup)" : "Silent Heart, Shuffle & Repeat Fix (No Spotify Popup)",
                de ? new string[]
                {
                    "Heart-Button unterstützt jetzt Spotifys ExpandCollapsePattern direkt im Hintergrund und bleibt sofort rot",
                    "Spotify poppt beim Drücken von Heart, Shuffle oder Repeat nicht mehr kurz auf dem Bildschirm auf",
                    "Shuffle-Fallback nutzt jetzt stilles Windows SMTC statt Fenster-Restore"
                } : new string[]
                {
                    "Heart button now supports Spotify's ExpandCollapsePattern directly in the background and stays red immediately",
                    "Prevented Spotify from popping up or flashing on screen when clicking Heart, Shuffle, or Repeat",
                    "Shuffle fallback now uses silent Windows SMTC instead of restoring the Spotify window"
                }, curVer);

            Add(list, "v3.5.0", "2026-12-24",
                de ? "Auto-Screensaver (Idle Fullscreen) & Audial.exe Migration" : "Auto Screensaver (Idle Fullscreen) & Audial.exe Migration",
                de ? new string[]
                {
                    "Neuer Auto-Screensaver im Fullscreen-Tab: Blendet nach einstellbarer Inaktivität (1-30 Min.) sanft ins Vollbild ein, solange Spotify läuft",
                    "Mehrstufige Kino-Einblendung ohne schwarzes Aufblitzen + sofortiges sanftes Ausblenden bei Mausbewegung oder Tastendruck",
                    "Saubere Migration auf Audial.exe, %AppData%\\Audial\\settings.ini und Windows-Autostart-Eintrag 'Audial' ohne Einstellungsverlust"
                } : new string[]
                {
                    "New Auto Screensaver (Idle Fullscreen) in Fullscreen settings with configurable delay (1-30 min) while Spotify is playing",
                    "Staged cinematic fade-in animation (no abrupt pop or flash) with instant smooth fade-out on mouse movement or key press",
                    "Clean migration to Audial.exe, %AppData%\\Audial\\settings.ini, and Windows startup entry 'Audial' preserving all existing settings"
                }, curVer);

            Add(list, "v3.4.0", "2026-12-22",
                de ? "Audial Rebrand & dynamisches neues Logo" : "Audial Rebrand & Dynamic New Logo",
                de ? new string[]
                {
                    "Neuer Name: SpotiDial heißt jetzt Audial (UI, Tray-Menü, Fullscreen & Auto-Updater auf SplxtSmly/Audial)",
                    "Neues dynamisches Audial-Logo mit zulaufendem Lautstärkebogen und Drehregler-Kern",
                    "Live-Farbsync im Tray-Icon & in der Sidebar: Das Logo färbt sich automatisch mit deiner Akzentfarbe oder dem aktuellen Song-Cover"
                } : new string[]
                {
                    "New identity: SpotiDial is now Audial across the app, tray menu, Fullscreen, and GitHub auto-updater (SplxtSmly/Audial)",
                    "New Audial C1 vector logo featuring a tapered volume sweep arc and precision dial core",
                    "Dynamic tray icon & sidebar branding that automatically recolors with your chosen accent color or live album cover color"
                }, curVer);

            Add(list, "v3.3.1", "2026-12-22",
                de ? "Hochkant-Fullscreen, ruhiger Hover-Text & Skip-Text-Fix" : "Portrait Fullscreen, Flicker-Free Hover Text & Skip Fix",
                de ? new string[]
                {
                    "Eigenes Hochkant-Layout (9:16) für Fullscreen: großes vertikales Cover & Vinyl, zentriertes 3-Reihen-Dock & verzerrungsfreie Backdrops",
                    "Hover-Texte in den Einstellungen flackern und verdunkeln sich beim Hovern/Verlassen nicht mehr und behalten konstant ihre Farbe",
                    "„Nächster Titel“ / „Vorheriger Titel“-Anzeige in Cover-, Compact-, Wave- und EQ-Overlays wechselt nach dem Skippen wieder sauber auf %"
                } : new string[]
                {
                    "Dedicated portrait (9:16) Fullscreen layout with bold vertical Cover & Vinyl stacking, centered 3-row dock & aspect-correct backdrops",
                    "Eliminated Settings hover text flicker and darkening — button text now scales smoothly down while keeping constant color & brightness",
                    "Fixed Next/Previous track text getting stuck in Cover, Compact, Wave & EQ overlays so it cleanly returns to volume %"
                }, curVer);

            Add(list, "v3.3.0", "2026-12-22",
                de ? "Fullscreen-Studio (Test), Cover-Hintergründe & Live-Sync" : "Fullscreen Studio (Test), Artwork Backdrops & Live Sync",
                de ? new string[]
                {
                    "Neues Vollbild-Now-Playing-Studio (F11 / Strg+F) mit 3 Ansichten: Cover, Vinyl & Ambient",
                    "Eigener Vollbild-Tab in den Einstellungen mit 3 Cover-Hintergründen (Cover, Drehend, Atmosphärisch) & Intensität",
                    "Rechtsklick-Menü auf dem Overlay mit Vollbild-Schnelleinstellungen (deaktiviert bei Click-Through)",
                    "Nahtlose endlose Vinyl-Rotation, hochauflösende Cover & weichere 128/240-Punkt-Waveforms",
                    "Echter Zwei-Wege-Sync für Lieblingssongs (Herz) & 3-Stufen Smart Shuffle direkt mit Spotify"
                } : new string[]
                {
                    "New Fullscreen Now-Playing studio (F11 / Ctrl+F) with 3 minimal stages: Cover, Vinyl & Ambient",
                    "Dedicated Fullscreen settings tab with 3 album artwork backdrops (Artwork, Spinning, Atmospheric) & intensity slider",
                    "Overlay right-click context menu with Fullscreen Quick Settings (strictly disabled when Click-through is ON)",
                    "Seamless continuous Vinyl rotation, hi-res album art & smoother 128/240-point audio waveforms",
                    "Live two-way Spotify sync for Liked Songs (Heart) & real 3-state Smart Shuffle without stealing focus"
                }, curVer);

            Add(list, "v3.2.2", "2026-12-21",
                de ? "Scrollende Songtitel & kompaktere Overlay-Einstellungen" : "Scrolling Song Titles & Bundled Overlay Settings",
                de ? new string[]
                {
                    "Neue Songtitel-Auswahl (Aus / Kürzen / Scrollen) für alle 9 Overlay-Layouts inkl. Vinyl",
                    "Lange Songtitel und Künstler pausieren kurz am Anfang und scrollen sanft bei 40 FPS durch",
                    "Overlay-Einstellungen übersichtlich in 3-fach-Regler gebündelt (Sichtbarkeit, Klicks durchlassen, Songtitel)"
                } : new string[]
                {
                    "New Song title mode (Off / Trim / Scroll) working across all 9 overlay layouts including Vinyl",
                    "Long song titles & artists pause briefly at the start and glide smoothly at 40 FPS instead of ending with ...",
                    "Bundled Overlay display switches into clean 3-way segmented controls (Visibility, Click-through, Song title)"
                }, curVer);

            Add(list, "v3.2.1", "2026-12-21",
                de ? "Click-Through-Overlay & bedienbare Controls" : "Click-Through Overlay & Interactive Controls",
                de ? new string[]
                {
                    "Neue Option „Klicks durchlassen“ unter „Overlay immer anzeigen“ (Klicks gehen direkt an Apps/Spiele durch)",
                    "Zusätzliche Option „Buttons & Regler bedienbar“: Lautstärke-Regler, Fortschritt & Buttons bleiben klickbar",
                    "„Overlay verschieben“ pausiert Click-Through automatisch zum Neupositionieren",
                    "Seitenleisten-Version wird jetzt automatisch aus der App-Version geladen"
                } : new string[]
                {
                    "New Click-through overlay toggle beneath Keep overlay visible so clicks pass through to apps & games",
                    "Optional Interactive buttons & sliders sub-toggle keeps volume bars, knobs, seek bar & playback buttons clickable",
                    "Move overlay automatically pauses click-through while repositioning",
                    "Sidebar version badge now reads dynamically from the app version"
                }, curVer);

            Add(list, "v3.2.0", "2026-12-21",
                de ? "3 Retro-Layouts, Smart Shuffle & Wave-Upgrade" : "3 Retro Layouts, Smart Shuffle & Wave Upgrade",
                de ? new string[]
                {
                    "Kassettendeck-Overlay mit Auswurf-/Einlege-Animation, drehenden Spulen & Studio-Fader",
                    "Split-Flap-Display mit 3D-Klapp-Cover, schnellem Titel-Flip & eigenen Lautstärke-Ziffern",
                    "Hi-Fi-Receiver mit VFD-Scan-Wipe, animierter L/R-LED-Anzeige & drehbarem Metall-Regler",
                    "Smart Shuffle (3-Stufen-Zyklus mit Sparkle-Icon) im Shuffle-Button der Extra-Steuerung",
                    "Dynamischere Wave-Animation (klein & ruhig bei leiser, hoch & schnell bei lauter Musik) & 5-Min.-Update-Check"
                } : new string[]
                {
                    "Cassette Deck overlay with eject/reload track-skip animation, spinning reels & studio fader",
                    "Split-Flap Display with 3D flipping album art, rapid title cascade & independent volume digits",
                    "Hi-Fi Receiver with VFD scan-wipe, volume-driven stereo LED peak-hold & draggable rotary knob",
                    "Smart Shuffle 3-state cycling (Off → Shuffle → Smart Shuffle ✦) in the extra controls bar",
                    "Expanded Wave quiet-to-loud dynamics & faster 5-minute update checks with clickable release notifications"
                }, curVer);

            Add(list, "v3.1.0", "2026-12-20",
                de ? "Hintergrund-Stile, Live-Blur & Shutter-Schalter" : "Background Modes, Live Blur & Shutter Switches",
                de ? new string[]
                {
                    "Hintergrund-Stile: Glas, Getönt (Akzentfarbe) & Transparent (ohne Unschärfe)",
                    "Regler für Hintergrund-Deckkraft (0–100%) im Stil-Tab",
                    "Automatischer Live-Blur-Refresh im Hintergrund & live während des Ziehens",
                    "Neue Dual-Blade Shutter-Schalter mit Feder-Animation & Hover-Vorschau",
                    "Position im Overlay-Tab, Optik & Zeit im Stil-Tab & mehrzeilige Tooltips"
                } : new string[]
                {
                    "Background modes: Glass, Tinted (accent color) & Transparent (no blur)",
                    "Background opacity slider (0–100%) in Style settings",
                    "Automatic real-time backdrop refresh when stationary and while dragging",
                    "Redesigned Dual-Blade mechanical shutter toggles with spring & hover peek",
                    "Swapped Position to Overlay tab, Appearance & Timing to Style, plus wrapped tooltips"
                }, curVer);

            Add(list, "v3.0.0", "2026-12-20",
                de ? "Redesign, 4 Schriften, Changelog-Tabs & Vinyl-Swap" : "Redesign, 4 Fonts, Changelog Tabs & Vinyl Swap",
                de ? new string[]
                {
                    "Neues mattes Graphite-UI (4 Tabs) & eigenes Tray-Menü",
                    "4 wechselbare Schriften (Space Grotesk, Doto Rounded, Oxanium, Unbounded)",
                    "Temporäre Tabs: Changelog & Was ist neu (bleibt nach Update offen)",
                    "Vinyl-Skip-Animation (Tonarm ab/auf + altes/neues Cover) & Extra-Buttons",
                    "Bis zu -84% CPU & -68% RAM + globale Einstellungen in %AppData%\\SpotiDial"
                } : new string[]
                {
                    "Matte graphite Settings redesign (4 tabs) & custom Tray Menu",
                    "4 switchable fonts (Space Grotesk, Doto Rounded, Oxanium, Unbounded)",
                    "Temporary Changelog & What's new tabs (persists after update restart)",
                    "Mechanical Vinyl skip swap animation (arm off/on + covers) & extra buttons",
                    "Up to -84% CPU & -68% RAM + global settings in %AppData%\\SpotiDial"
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
                de ? "Audial - 6 Layouts & RAM-Optimierung" : "Audial - 6 Layouts & Memory Overhaul",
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
