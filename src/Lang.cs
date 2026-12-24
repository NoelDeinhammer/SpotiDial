using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SpotifyVolumeKnob
{
    public static class Lang
    {
        private static string _current = "en";
        private static readonly Dictionary<string, string> En = new Dictionary<string, string>();
        private static readonly Dictionary<string, string> De = new Dictionary<string, string>();

        public static string Current
        {
            get { return _current; }
            set { _current = (value == "de") ? "de" : "en"; }
        }

        public static string DetectDefault()
        {
            try
            {
                return CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "de" ? "de" : "en";
            }
            catch
            {
                return "en";
            }
        }

        public static string T(string key)
        {
            string val;
            Dictionary<string, string> dict = _current == "de" ? De : En;
            if (dict.TryGetValue(key, out val)) return val;
            if (En.TryGetValue(key, out val)) return val;
            return key;
        }

        public static string F(string key, params object[] args)
        {
            return string.Format(T(key), args);
        }

        private static void Add(string key, string en, string de)
        {
            En[key] = en;
            De[key] = de;
        }

        static Lang()
        {
            Add("app.title", "Audial", "Audial");
            Add("app.short", "Audial", "Audial");
            Version ver = AppUpdater.CurrentVersion;
            string shortVer = (ver.Build > 0) ? ("v" + ver.Major + "." + ver.Minor + "." + ver.Build) : ("v" + ver.Major + "." + ver.Minor);
            Add("tag.version", shortVer, shortVer);
            Add("tag.portable", "Portable", "Portable");
            Add("tab.general", "General", "Allgemein");
            Add("tab.appearance", "Appearance", "Aussehen");
            Add("tab.controls", "Shortcuts", "Kürzel");
            Add("sub.general", "Hotkeys, behavior & language", "Tasten, Verhalten & Sprache");
            Add("sub.appearance", "Glass style, cover & placement", "Glas-Stil, Cover & Position");
            Add("tab.overlay", "Overlay", "Overlay");
            Add("tab.style", "Style", "Stil");
            Add("tab.fullscreen", "Fullscreen", "Vollbild");
            Add("sub.overlay", "What shows up, and for how long", "Was erscheint und wie lange");
            Add("sub.style", "Look, color & placement", "Look, Farbe & Position");
            Add("sec.display", "DISPLAY", "ANZEIGE");
            Add("sec.tuning", "APPEARANCE & TIMING", "OPTIK & ZEIT");
            Add("lbl.size", "Overlay size", "Overlay-Größe");
            Add("lbl.autohide", "Auto-hide after", "Ausblenden nach");
            Add("lbl.sensitivity", "Audio sensitivity", "Audio-Empfindlichkeit");
            Add("lbl.bgstyle", "Background", "Hintergrund");
            Add("lbl.bgstyle.sub", "Glass: blurred desktop backdrop\nTinted: blurred glass tinted with accent color\nTransparent: no background or blur", "Glas: verschwommener Hintergrund\nGetönt: Glas leicht mit Akzentfarbe getönt\nTransparent: kein Hintergrund & keine Unschärfe");
            Add("bg.glass", "Glass", "Glas");
            Add("bg.tinted", "Tinted", "Getönt");
            Add("bg.transparent", "Transparent", "Transparent");
            Add("lbl.opacity", "Background opacity", "Hintergrund-Deckkraft");
            Add("opacity.off", "Off", "Aus");
            Add("sub.controls", "Click any keycap to rebind", "Kürzel anklicken zum Ändern");
            Add("status.playing", "Playing", "Läuft");
            Add("status.paused", "Paused", "Pausiert");
            Add("status.idle", "Not playing", "Nichts aktiv");
            Add("btn.move", "Move", "Verschieben");
            Add("btn.reload", "Reload hotkeys", "Hotkeys neu laden");
            Add("tip.dock", "Double-click header to dock to tray", "Doppelklick oben dockt ans Tray");
            Add("icon.cover.short", "Cover", "Cover");
            Add("icon.spotify.short", "Compact", "Kompakt");
            Add("icon.knob.short", "Dial", "Rad");
            Add("icon.vinyl.short", "Vinyl", "Vinyl");
            Add("icon.eq.short", "EQ", "EQ");
            Add("icon.wave.short", "Wave", "Welle");
            Add("icon.cassette.short", "Cassette", "Kassette");
            Add("icon.splitflap.short", "Split-Flap", "Split-Flap");
            Add("icon.hifi.short", "Hi-Fi", "Hi-Fi");
            Add("color.cover.short", "Cover", "Cover");
            Add("color.fixed.short", "Fixed", "Fest");

            Add("sec.hotkey", "HOLD HOTKEY", "HALTE-TASTE");
            Add("sec.step", "VOLUME STEP", "LAUTSTÄRKE-SCHRITT");
            Add("sec.behavior", "BEHAVIOR", "VERHALTEN");
            Add("sec.language", "LANGUAGE", "SPRACHE");
            Add("opt.wheel", "Also use mouse wheel", "Auch Mausrad verwenden");
            Add("opt.wheel.sub", "Hold hotkey + scroll to change Spotify volume", "Halte-Taste + Scrollen ändert die Spotify-Lautstärke");
            Add("opt.startup", "Start with Windows", "Mit Windows starten");
            Add("opt.startup.sub", "Launch quietly in the system tray", "Startet leise im Infobereich");
            Add("opt.pausezero", "Auto-pause at 0%", "Auto-Pause bei 0%");
            Add("opt.pausezero.sub", "Pause at 0% and resume when turning volume up", "Bei 0 % pausieren & beim Hochdrehen fortsetzen");
            Add("gen.tip", "Tip: double-click the tray icon to open these settings.", "Tipp: Doppelklick auf das Tray-Symbol öffnet diese Einstellungen.");

            Add("sec.overlay", "OVERLAY", "OVERLAY");
            Add("opt.osd", "Show volume overlay", "Lautstärke-Overlay anzeigen");
            Add("opt.osd.sub", "Liquid glass pill whenever something changes", "Liquid-Glass-Pille bei jeder Änderung");
            Add("opt.visibility", "Visibility", "Sichtbarkeit");
            Add("opt.visibility.sub", "Off: hide the overlay completely.\nAuto-hide: pops up on volume or media changes.\nAlways on: stays pinned on screen (0% CPU when paused).", "Aus: Overlay komplett ausblenden.\nAuto: erscheint bei Lautstärke- oder Medienänderungen.\nImmer an: bleibt dauerhaft sichtbar (0% CPU bei Pause).");
            Add("vis.off", "Off", "Aus");
            Add("vis.auto", "Auto-hide", "Auto");
            Add("vis.always", "Always on", "Immer an");
            Add("opt.alwaysshow", "Keep overlay visible", "Overlay immer anzeigen");
            Add("opt.alwaysshow.sub", "Stay on screen instead of auto-hiding", "Bleibt sichtbar statt automatisch auszublenden");
            Add("opt.clickthrough", "Click-through", "Klicks durchlassen");
            Add("opt.clickthrough.sub", "Off: normal interactive overlay.\nControls: clicks pass through the card, while sliders & buttons stay clickable.\nFull: 100% click-through everywhere (use Move to reposition).", "Aus: normales klickbares Overlay.\nSteuerung: Klicks gehen durch die Karte, aber Regler & Buttons bleiben klickbar.\nKomplett: 100% klickdurchlässig (zum Verschieben „Verschieben“ nutzen).");
            Add("ct.off", "Off", "Aus");
            Add("ct.controls", "Controls", "Steuerung");
            Add("ct.full", "Full", "Komplett");
            Add("autohide.disabled", "Always on", "Immer an");
            Add("opt.titlemode", "Song title", "Songtitel");
            Add("opt.titlemode.sub", "Off: hide track title & artist.\nTrim: shorten long titles with ...\nScroll: smoothly scroll long titles across the overlay.", "Aus: Songtitel & Künstler ausblenden.\nKürzen: zu lange Titel mit ... abkürzen.\nScrollen: zu lange Titel sanft durchlaufen lassen.");
            Add("title.off", "Off", "Aus");
            Add("title.trim", "Trim", "Kürzen");
            Add("title.scroll", "Scroll", "Scrollen");
            Add("opt.track", "Show current track", "Aktuellen Titel anzeigen");
            Add("opt.track.sub", "Animated song title, artist & equalizer bars", "Animierter Songtitel, Künstler & Equalizer");
            Add("opt.trackpop", "Popup on track change", "Bei Titelwechsel einblenden");
            Add("opt.trackpop.sub", "Briefly show the overlay when a new song starts (Auto-hide mode)", "Overlay kurz zeigen, wenn ein neuer Song startet (im Auto-Modus)");
            Add("osd.paused", "Paused", "Pausiert");
            Add("sec.accent", "ACCENT COLOR", "AKZENTFARBE");
            Add("sec.iconmode", "OVERLAY STYLE", "OVERLAY-STIL");
            Add("icon.cover", "Album card", "Cover-Karte");
            Add("icon.spotify", "Compact capsule", "Kompakt-Kapsel");
            Add("icon.knob", "Rotary dial", "Drehrad");
            Add("icon.vinyl", "Turntable", "Plattenspieler");
            Add("icon.eq", "Spectrum EQ", "Spektrum-EQ");
            Add("icon.wave", "Waveform ribbon", "Wellenform");
            Add("icon.cassette", "Cassette deck", "Kassettendeck");
            Add("icon.splitflap", "Split-flap display", "Split-Flap-Anzeige");
            Add("icon.hifi", "Hi-Fi receiver", "Hi-Fi-Receiver");
            Add("sec.colormode", "PILL COLOR", "PILLEN-FARBE");
            Add("color.cover", "Cover color", "Cover-Farbe");
            Add("color.fixed", "Fixed color", "Feste Farbe");
            Add("sec.font", "FONT", "SCHRIFTART");
            Add("font.SpaceGrotesk", "Space Grotesk", "Space Grotesk");
            Add("font.Doto", "Doto", "Doto");
            Add("font.Oxanium", "Oxanium", "Oxanium");
            Add("font.Unbounded", "Unbounded", "Unbounded");
            Add("sec.size", "SIZE", "GRÖSSE");
            Add("sec.autohide", "AUTO-HIDE AFTER", "AUSBLENDEN NACH");
            Add("sec.sensitivity", "AUDIO SENSITIVITY", "AUDIO-EMPFINDLICHKEIT");
            Add("sec.position", "POSITION", "POSITION");
            Add("btn.reposition", "Drag to reposition", "Per Drag verschieben");
            Add("btn.preview", "Preview", "Vorschau");
            Add("btn.reset", "Reset", "Zurücksetzen");
            Add("pos.default", "Default position (bottom center)", "Standardposition (unten mittig)");
            Add("pos.saved", "Saved position: {0}, {1}", "Gespeicherte Position: {0}, {1}");
            Add("pos.hint", "Click or drag on the mini screen", "Auf den Mini-Bildschirm klicken oder ziehen");

            Add("ctl.hint", "Click a shortcut to change it  ·  × removes  ·  + adds", "Kürzel anklicken zum Ändern  ·  × entfernt  ·  + fügt hinzu");
            Add("ctl.press", "Press keys…", "Tasten drücken…");
            Add("ctl.recording", "Press your combo now  ·  Esc cancels", "Jetzt Kombination drücken  ·  Esc bricht ab");
            Add("ctl.reset", "Reset to defaults", "Standard wiederherstellen");
            Add("ctl.replaced", "That combo was used elsewhere – moved here", "Kombination war schon belegt – hierher verschoben");
            Add("ctl.invalid", "Left/right click needs a held key or button", "Links-/Rechtsklick braucht eine gehaltene Taste");
            Add("ctl.restored", "Default shortcuts restored", "Standard-Kürzel wiederhergestellt");
            Add("ctl.saved", "Shortcut saved", "Kürzel gespeichert");

            Add("action.VolumeUp", "Volume up", "Lauter");
            Add("action.VolumeDown", "Volume down", "Leiser");
            Add("action.PlayPause", "Play / Pause", "Play / Pause");
            Add("action.NextTrack", "Next track", "Nächster Titel");
            Add("action.PrevTrack", "Previous track", "Vorheriger Titel");
            Add("action.Mute", "Mute", "Stumm");
            Add("action.Preset25", "Volume 25%", "Lautstärke 25%");
            Add("action.Preset50", "Volume 50%", "Lautstärke 50%");
            Add("action.Preset75", "Volume 75%", "Lautstärke 75%");
            Add("action.Preset100", "Volume 100%", "Lautstärke 100%");

            Add("hold.Ctrl", "Ctrl", "Strg");
            Add("hold.Alt", "Alt", "Alt");
            Add("hold.Shift", "Shift", "Shift");
            Add("hold.Win", "Win", "Win");
            Add("hold.CtrlShift", "Ctrl+Shift", "Strg+Shift");
            Add("hold.CtrlAlt", "Ctrl+Alt", "Strg+Alt");
            Add("hold.MouseMiddle", "Middle", "Mitte");
            Add("hold.MouseX1", "Back", "Zurück");
            Add("hold.MouseX2", "Forward", "Vor");
            Add("hold.MouseRight", "Right", "Rechts");

            Add("input.MouseLeft", "Left click", "Linksklick");
            Add("input.MouseRight", "Right click", "Rechtsklick");
            Add("input.MouseMiddle", "Middle click", "Mittelklick");
            Add("input.MouseX1", "Back btn", "Zurück-Taste");
            Add("input.MouseX2", "Forward btn", "Vor-Taste");
            Add("input.WheelUp", "Wheel ↑", "Rad ↑");
            Add("input.WheelDown", "Wheel ↓", "Rad ↓");

            Add("key.knob", "Knob press", "Knopfdruck");
            Add("key.volup", "Vol +", "Vol +");
            Add("key.voldown", "Vol −", "Vol −");
            Add("key.space", "Space", "Leertaste");
            Add("key.enter", "Enter", "Enter");
            Add("key.tab", "Tab", "Tab");
            Add("key.del", "Del", "Entf");
            Add("key.ins", "Ins", "Einfg");
            Add("key.home", "Home", "Pos1");
            Add("key.end", "End", "Ende");
            Add("key.pgup", "PgUp", "Bild ↑");
            Add("key.pgdn", "PgDn", "Bild ↓");
            Add("key.back", "Backspace", "Rücktaste");
            Add("key.esc", "Esc", "Esc");
            Add("key.mplay", "Media Play", "Medien Play");
            Add("key.mnext", "Media Next", "Medien Weiter");
            Add("key.mprev", "Media Prev", "Medien Zurück");
            Add("key.mstop", "Media Stop", "Medien Stopp");

            Add("osd.muted", "Muted", "Stumm");
            Add("osd.nosession", "No active audio session", "Keine aktive Audiositzung");
            Add("osd.dragmove", "Drag to move", "Ziehen zum Verschieben");
            Add("osd.dragplace", "Drag to place", "Ziehen zum Platzieren");
            Add("osd.done", "Done", "Fertig");

            Add("tray.header", "Spotify Volume  ·  hold {0}", "Spotify-Lautstärke  ·  halte {0}");
            Add("tray.settings", "Open settings…", "Einstellungen öffnen…");
            Add("tray.fullscreen", "Fullscreen mode (F11)", "Vollbildmodus (F11)");
            Add("tray.move", "Move overlay…", "Overlay verschieben…");
            Add("tray.preview", "Preview overlay", "Overlay-Vorschau");
            Add("tray.reload", "Reload hotkeys", "Hotkeys neu laden");
            Add("tray.osd", "Show volume overlay", "Lautstärke-Overlay anzeigen");
            Add("tray.startup", "Start with Windows", "Mit Windows starten");
            Add("tray.exit", "Exit", "Beenden");
            Add("tray.tooltip", "Audial - hold {0}", "Audial - halte {0}");
            Add("balloon", "Hold {0} + turn your volume knob. Double-click the tray icon for settings.",
                           "Halte {0} und dreh am Lautstärkerad. Doppelklick aufs Tray-Symbol öffnet die Einstellungen.");

            Add("lang.de", "Deutsch", "Deutsch");
            Add("lang.en", "English", "English");
            Add("ctl.custompresets", "Custom volume presets", "Eigene Lautstärke-Presets");
            Add("ctl.custompresets.hint", "Standard: 25 / 50 / 75 / 100%", "Standard: 25 / 50 / 75 / 100 %");
            Add("ctl.preset.custom", "Preset {0}", "Preset {0}");
            Add("btn.default", "Default", "Standard");
            Add("sec.osdcontrols", "PLAYBACK CONTROLS", "WIEDERGABE");
            Add("sec.osdprogress", "PROGRESS & TIME", "FORTSCHRITT");
            Add("opt.extracontrols", "Extra playback buttons", "Zusätzliche Buttons");
            Add("opt.extracontrols.sub", "Show shuffle / Smart Shuffle, repeat & like buttons in overlay", "Zufall / Smart Shuffle, Wiederholen & Gefällt-mir im Overlay anzeigen");
            Add("reveal.off", "Off", "Aus");
            Add("reveal.hover", "Hover", "Hover");
            Add("reveal.always", "Always", "Immer");
            Add("tog.on", "ON", "AN");
            Add("tog.off", "OFF", "AUS");

            Add("upd.title", "Update v{0}", "Update v{0}");
            Add("upd.sub", "Download & install", "Laden & installieren");
            Add("upd.downloading", "Downloading… {0}%", "Lädt… {0}%");
            Add("upd.installing", "Installing…", "Installiert…");
            Add("upd.retry", "Tap to retry", "Erneut versuchen");
            Add("upd.err.short", "Update failed", "Update-Fehler");
            Add("upd.check", "Check for updates", "Nach Updates suchen");
            Add("upd.tray.update", "Update available (v{0}) - Install", "Update verfügbar (v{0}) - Installieren");
            Add("upd.notify.title", "Audial v{0} released", "Audial v{0} ist da");
            Add("upd.found", "New update v{0} is available - click to see what's new & install.", "Neues Update v{0} verfügbar - klicken für Neuheiten & Installation.");
            Add("upd.ready", "Ready to install", "Bereit zur Installation");
            Add("upd.installbtn", "Download & install v{0}", "v{0} laden & installieren");
            Add("upd.clickhint", "One-click update", "Ein-Klick-Update");
            Add("upd.uptodate", "Already on the latest version (v{0}).", "Du nutzt bereits die neueste Version (v{0}).");
            Add("upd.checkfail", "Update check failed.", "Update-Suche fehlgeschlagen.");
            Add("upd.dlfail", "Download failed.", "Download fehlgeschlagen.");
            Add("upd.verifyfail", "File check failed.", "Dateiprüfung fehlgeschlagen.");
            Add("upd.writefail", "No write access.", "Kein Schreibzugriff.");
            Add("upd.updated", "Updated to v{0}.", "Auf v{0} aktualisiert.");
            Add("cl.upd.title", "Updating to v{0}", "Update auf v{0}");
            Add("cl.keychanges", "KEY CHANGES", "WICHTIGE ÄNDERUNGEN");
            Add("cl.full.github", "Full changelog on GitHub ↗", "Vollständiges Changelog auf GitHub ↗");
            Add("cl.all.github", "All releases on GitHub ↗", "Alle Releases auf GitHub ↗");
            Add("cl.hide", "Hide", "Ausblenden");
            Add("cl.close", "Close", "Schließen");
            Add("cl.history.title", "Changelog", "Changelog");
            Add("cl.count", "{0} versions", "{0} Versionen");
            Add("cl.current", "CURRENT", "AKTUELL");
            Add("cl.tip", "View changelog", "Changelog anzeigen");
            Add("cl.fallback.note", "Open the full release notes on GitHub for details.", "Öffne die vollständigen Release-Notes auf GitHub für Details.");
            Add("tab.changelog", "Changelog", "Changelog");
            Add("tab.whatsnew", "What's new", "Was ist neu");
            Add("cl.newupdate", "NEW UPDATE", "NEUES UPDATE");
            Add("cl.highlights", "WHAT'S NEW", "NEU IN DIESER VERSION");
            Add("cl.autorestart", "Restarts automatically when ready", "Startet danach automatisch neu");
            Add("cl.updated.badge", "UPDATED", "AKTUALISIERT");
            Add("cl.installed", "Installed successfully", "Erfolgreich installiert");
            Add("cl.allset", "You're all set", "Alles bereit");

            Add("fs.open.tip", "Fullscreen (F11)", "Vollbild (F11)");
            Add("fs.idle.sub", "Play a track in Spotify to begin", "Spiele einen Song in Spotify ab");
            Add("fs.stage.cover", "Cover", "Cover");
            Add("fs.stage.vinyl", "Vinyl", "Vinyl");
            Add("fs.stage.ambient", "Ambient", "Ambient");

            Add("sec.fs.stage", "FULLSCREEN VIEW", "VOLLBILD-ANSICHT");
            Add("sec.fs.bg", "ALBUM ARTWORK BACKGROUND", "ALBUM-COVER HINTERGRUND");
            Add("fs.bg.artwork", "Album Artwork", "Album-Cover");
            Add("fs.bg.artwork.sub", "Use the current album artwork as the background", "Aktuelles Album-Cover direkt als Hintergrund nutzen");
            Add("fs.bg.spinning", "Spinning Cover", "Rotierendes Cover");
            Add("fs.bg.spinning.sub", "Subtly spin the blurred album cover smoothly in the background", "Weichgezeichnetes Cover sanft im Hintergrund drehen");
            Add("fs.bg.atmospheric", "Atmospheric Blur", "Atmosphärischer Blur");
            Add("fs.bg.atmospheric.sub", "Partially transparent artwork with strong blur for a soft atmospheric backdrop", "Leicht transparentes Cover mit starkem Blur für weiche Atmosphäre");
            Add("lbl.fs.bgopacity", "Backdrop intensity", "Hintergrund-Intensität");
            Add("sec.fs.idle", "AUTO SCREENSAVER", "AUTO-BILDSCHIRMSCHONER");
            Add("opt.fs.idle", "Auto Fullscreen when idle", "Auto-Vollbild bei Inaktivität");
            Add("opt.fs.idle.sub", "Gently fade into Fullscreen while Spotify plays and you are away; closes on mouse or key", "Blendet sanft ins Vollbild ein, wenn Spotify läuft und du inaktiv bist; schließt bei Maus/Taste");
            Add("lbl.fs.idledelay", "Start after", "Starten nach");
            Add("lbl.fs.mins", "{0} min", "{0} Min.");
            Add("btn.fs.launch", "Open Fullscreen (F11)", "Vollbild öffnen (F11)");

            Add("ctx.overlay.title", "Overlay", "Overlay");
            Add("ctx.fs.title", "Fullscreen Quick Settings", "Vollbild-Schnelleinstellungen");
            Add("ctx.fs.open", "Open Fullscreen (F11)", "Vollbild öffnen (F11)");
            Add("ctx.fs.quick", "Fullscreen Quick Settings…", "Vollbild-Schnelleinstellungen…");
            Add("ctx.fs.settings", "All Fullscreen settings…", "Alle Vollbild-Einstellungen…");
            Add("ctx.fs.exit", "Exit Fullscreen", "Vollbild beenden");
            Add("ctx.always", "Always on", "Immer an");
            Add("ctx.clickthrough", "Click-through", "Klicks durchlassen");
        }

        public static string ActionName(ActionKind a)
        {
            return T("action." + a.ToString());
        }

        public static string HoldName(HoldKind h, HoldKind main)
        {
            HoldKind r = Bindings.Resolve(h, main);
            if (r == HoldKind.None || r == HoldKind.Main) return "";
            return T("hold." + r.ToString());
        }

        public static string InputName(InputKind input, int vk)
        {
            if (input == InputKind.Key) return KeyName(vk);
            return T("input." + input.ToString());
        }

        public static string BindingText(KeyBinding b, HoldKind main)
        {
            string hold = HoldName(b.Hold, main);
            string input = InputName(b.Input, b.Vk);
            if (string.IsNullOrEmpty(hold)) return input;
            return hold + " + " + input;
        }

        public static string KeyName(int vk)
        {
            switch (vk)
            {
                case 0xAF: return T("key.volup");
                case 0xAE: return T("key.voldown");
                case 0xAD: return T("key.knob");
                case 0x25: return "←";
                case 0x26: return "↑";
                case 0x27: return "→";
                case 0x28: return "↓";
                case 0x20: return T("key.space");
                case 0x0D: return T("key.enter");
                case 0x09: return T("key.tab");
                case 0x2E: return T("key.del");
                case 0x2D: return T("key.ins");
                case 0x24: return T("key.home");
                case 0x23: return T("key.end");
                case 0x21: return T("key.pgup");
                case 0x22: return T("key.pgdn");
                case 0x08: return T("key.back");
                case 0x1B: return T("key.esc");
                case 0xB3: return T("key.mplay");
                case 0xB0: return T("key.mnext");
                case 0xB1: return T("key.mprev");
                case 0xB2: return T("key.mstop");
            }

            if (vk >= 0x30 && vk <= 0x39) return ((char)vk).ToString();
            if (vk >= 0x41 && vk <= 0x5A) return ((char)vk).ToString();
            if (vk >= 0x60 && vk <= 0x69) return "Num " + (vk - 0x60).ToString();
            if (vk >= 0x70 && vk <= 0x87) return "F" + (vk - 0x6F).ToString();

            try
            {
                uint scan = Native.MapVirtualKey((uint)vk, 0);
                if (scan != 0)
                {
                    StringBuilder sb = new StringBuilder(64);
                    int len = Native.GetKeyNameText((int)(scan << 16), sb, sb.Capacity);
                    if (len > 0) return sb.ToString();
                }
            }
            catch { }

            return "Key 0x" + vk.ToString("X2");
        }
    }
}
