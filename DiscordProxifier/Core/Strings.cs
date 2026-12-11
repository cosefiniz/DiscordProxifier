using System;
using System.Collections.Generic;

namespace DiscordUnblocker
{
    // UI text in English (default) and Turkish. Only these two languages are supported.
    // Logs stay in English so they can be shared and compared.
    public static partial class L
    {
        public static string Lang { get; set; } = "en";

        public static event Action Changed;

        public static void Set(string lang)
        {
            lang = lang == "tr" ? "tr" : "en";
            if (lang == Lang)
                return;
            Lang = lang;
            Changed?.Invoke();
        }

        public static string T(string key)
        {
            string[] v;
            if (!Table.TryGetValue(key, out v) && !GlassTable.TryGetValue(key, out v))
                return key;
            return Lang == "tr" ? v[1] : v[0];
        }

        public static string F(string key, params object[] args)
        {
            return string.Format(T(key), args);
        }

        // key -> { English, Turkish }
        static readonly Dictionary<string, string[]> Table = new Dictionary<string, string[]>
        {
            // Status card
            ["status.down"] = new[] { "Disconnected", "Bağlı değil" },
            ["status.connecting"] = new[] { "Connecting", "Bağlanıyor" },
            ["status.connected"] = new[] { "Connected", "Bağlı" },
            ["status.error"] = new[] { "Connection failed", "Bağlanamadı" },
            ["status.sub.down"] = new[] { "Connect to use Discord through the proxy", "Discord'u proxy ile kullanmak için bağlanın" },
            ["status.sub.connected"] = new[] { "Discord answers in {0} ms · {1}", "Discord {0} ms'de yanıt veriyor · {1}" },
            ["status.sub.unhealthy"] = new[] { "{0} stopped unexpectedly", "{0} beklenmedik şekilde durdu" },
            ["status.sub.error"] = new[] { "See the details below", "Ayrıntılar aşağıda" },
            ["btn.connect"] = new[] { "Connect", "Bağlan" },
            ["btn.disconnect"] = new[] { "Disconnect", "Bağlantıyı kes" },
            ["btn.cancel"] = new[] { "Cancel", "İptal" },
            ["btn.done"] = new[] { "Done", "Tamam" },
            ["tip.tray"] = new[] { "Hide to tray", "Tepsiye gizle" },
            ["tip.minimize"] = new[] { "Minimize", "Simge durumuna küçült" },

            // Progress (set by the proxy engine)
            ["progress.gost"] = new[] { "Starting local proxy", "Yerel proxy başlatılıyor" },
            ["progress.tor"] = new[] { "Connecting to Tor · {0}%", "Tor'a bağlanılıyor · %{0}" },
            ["progress.tor.bridge"] = new[] { "Connecting to Tor through {0} bridges · {1}%", "Tor'a {0} köprüleriyle bağlanılıyor · %{1}" },
            ["progress.warp.register"] = new[] { "Registering WARP device", "WARP cihazı kaydediliyor" },
            ["progress.warp.profile"] = new[] { "Creating WARP profile", "WARP profili oluşturuluyor" },
            ["progress.warp.connect"] = new[] { "Connecting to WARP", "WARP'a bağlanılıyor" },
            ["progress.warp.activating"] = new[] { "Waiting for the new WARP account to activate", "Yeni WARP hesabının etkinleşmesi bekleniyor" },
            ["progress.direct"] = new[] { "Starting direct connection", "Doğrudan bağlantı başlatılıyor" },
            ["mode.direct"] = new[] { "Direct", "Doğrudan" },
            ["route.direct.hint"] = new[] { "Fastest; no relay in between", "En hızlısı; araya sunucu girmez" },
            ["progress.auto"] = new[] { "Trying {0}", "{0} deneniyor" },
            ["autoroute"] = new[] { "Pick the fastest working route", "Çalışan en hızlı yolu otomatik seç" },
            ["route.auto.hint"] = new[] { "Auto · {0}", "Otomatik · {0}" },
            ["toast.auto.off"] = new[] { "Automatic route turned off", "Otomatik yol seçimi kapatıldı" },
            ["toast.auto.picked"] = new[] { "Using {0}", "{0} kullanılıyor" },
            ["toast.auto.picked.sub"] = new[] { "Picked automatically; the faster routes didn't work here", "Otomatik seçildi; daha hızlı yollar burada çalışmadı" },
            ["toast.reconnected"] = new[] { "Reconnected via {0}", "{0} ile yeniden bağlandı" },
            ["reason.resume"] = new[] { "After sleep", "Uykudan sonra" },
            ["reason.network"] = new[] { "Network changed", "Ağ değişti" },
            ["reason.dropped"] = new[] { "The connection had dropped", "Bağlantı kopmuştu" },
            ["toast.newcircuit"] = new[] { "New Tor exit selected", "Yeni Tor çıkış noktası seçildi" },
            ["toast.newcircuit.sub"] = new[] { "Discord had refused the previous one", "Discord öncekini reddetmişti" },
            ["action.NewCircuit"] = new[] { "New exit", "Yeni çıkış noktası" },
            ["progress.testing"] = new[] { "Checking Discord access", "Discord erişimi kontrol ediliyor" },

            // Route switch
            ["route.label"] = new[] { "Connection route", "Bağlantı yolu" },
            ["route.tor.hint"] = new[] { "Slower, works almost everywhere", "Daha yavaş, hemen her yerde çalışır" },
            ["route.warp.hint"] = new[] { "Fast; some providers block it", "Hızlı; bazı sağlayıcılar engelliyor" },
            ["autoconnect"] = new[] { "Connect when the app opens", "Uygulama açılınca bağlan" },

            // Discord client
            ["client.label"] = new[] { "Discord installation", "Discord kurulumu" },
            ["client.none"] = new[] { "No Discord installation found", "Discord kurulumu bulunamadı" },
            ["client.change"] = new[] { "Change", "Değiştir" },
            ["client.browse"] = new[] { "Choose Discord folder…", "Discord klasörünü seç…" },
            ["client.browse.desc"] = new[] { "Select the Discord folder (it contains Update.exe or app-* folders)", "Discord klasörünü seçin (içinde Update.exe veya app-* klasörleri olur)" },
            ["client.browse.invalid"] = new[] { "That folder doesn't look like a Discord installation", "Bu klasör bir Discord kurulumuna benzemiyor" },
            ["client.rescan"] = new[] { "Scan again", "Yeniden tara" },
            ["client.running.proxy"] = new[] { "Running through the proxy", "Proxy üzerinden çalışıyor" },
            ["client.running.direct"] = new[] { "Running without the proxy", "Proxy olmadan çalışıyor" },
            ["client.stopped"] = new[] { "Not running", "Çalışmıyor" },
            ["client.launch"] = new[] { "Launch", "Başlat" },
            ["client.restart"] = new[] { "Restart", "Yeniden başlat" },
            ["client.shortcut"] = new[] { "Use proxy in shortcut", "Kısayolda proxy kullan" },

            // Bottom bar
            ["btn.test"] = new[] { "Test", "Test" },
            ["btn.logs"] = new[] { "Logs", "Loglar" },
            ["btn.settings"] = new[] { "Settings", "Ayarlar" },

            // Toasts
            ["toast.connected"] = new[] { "Connected via {0}", "{0} ile bağlandı" },
            ["toast.disconnected"] = new[] { "Disconnected", "Bağlantı kesildi" },
            ["toast.mode"] = new[] { "Switched to {0}", "{0} moduna geçildi" },
            ["toast.mode.sub"] = new[] { "Discord reconnects in a few seconds", "Discord birkaç saniye içinde yeniden bağlanır" },
            ["toast.fallback"] = new[] { "WARP didn't work here, using Tor", "WARP burada çalışmadı, Tor kullanılıyor" },
            ["toast.test.ok"] = new[] { "Everything's reachable", "Her şeye ulaşılabiliyor" },
            ["toast.test.fail"] = new[] { "The test found a problem", "Test bir sorun buldu" },
            ["test.API"] = new[] { "API", "API" },
            ["test.CDN"] = new[] { "images", "görseller" },
            ["test.Media"] = new[] { "media", "medya" },
            ["test.Updater"] = new[] { "updater", "güncelleyici" },
            ["toast.test.detail"] = new[] { "API {0} · images {1} · media {2}", "API {0} · görseller {1} · medya {2}" },
            ["toast.discord.started"] = new[] { "Discord launched", "Discord başlatıldı" },
            ["toast.discord.restarted"] = new[] { "Discord restarted through the proxy", "Discord proxy üzerinden yeniden başlatıldı" },
            ["toast.discord.sub"] = new[] { "It may take a few seconds to appear", "Görünmesi birkaç saniye sürebilir" },
            ["toast.settings"] = new[] { "Settings applied, reconnecting", "Ayarlar uygulandı, yeniden bağlanılıyor" },
            ["toast.copied"] = new[] { "Logs copied", "Loglar kopyalandı" },
            ["toast.tray"] = new[] { "Still running in the tray", "Tepside çalışmaya devam ediyor" },
            ["toast.notconnected"] = new[] { "Connect first", "Önce bağlanın" },
            ["toast.leftovers"] = new[] { "Closed {0} leftover process(es)", "Kalan {0} süreç kapatıldı" },

            // Updates
            ["toast.update.app"] = new[] { "Version {0} is available", "{0} sürümü yayınlandı" },
            ["toast.update.tor"] = new[] { "A Tor update is available", "Tor güncellemesi var" },
            ["toast.update.sub"] = new[] { "Settings → Updates", "Ayarlar → Güncellemeler" },
            ["toast.dll.updated"] = new[] { "Proxy module updated to {0}", "Proxy modülü {0} sürümüne güncellendi" },
            ["settings.updates"] = new[] { "Updates", "Güncellemeler" },
            ["settings.tor.version"] = new[] { "Tor {0}", "Tor {0}" },
            ["settings.tor.unknown"] = new[] { "Tor (version unknown)", "Tor (sürüm bilinmiyor)" },
            ["settings.tor.check"] = new[] { "Update Tor", "Tor'u güncelle" },
            ["settings.app.version"] = new[] { "Discord Proxifier {0}", "Discord Proxifier {0}" },
            ["settings.app.check"] = new[] { "Check for updates", "Güncellemeleri denetle" },
            ["update.checking"] = new[] { "Checking…", "Denetleniyor…" },
            ["update.latest"] = new[] { "Up to date", "Güncel" },
            ["update.installing"] = new[] { "Installing {0}…", "{0} kuruluyor…" },
            ["update.done"] = new[] { "Updated to {0}", "{0} sürümüne güncellendi" },
            ["update.failed"] = new[] { "Update failed, see Logs", "Güncelleme başarısız, loglara bakın" },
            ["update.offline"] = new[] { "Couldn't reach the update server", "Güncelleme sunucusuna ulaşılamadı" },
            ["update.notconfigured"] = new[] { "No update source configured", "Güncelleme kaynağı ayarlanmamış" },
            ["update.available"] = new[] { "Version {0} available, download page opened", "{0} sürümü var, indirme sayfası açıldı" },

            // Self-update
            ["UPDATE.t"] = new[] { "Version {0} is ready", "{0} sürümü hazır" },
            ["UPDATE.d"] = new[] { "Installs in a few seconds. The proxy restarts briefly; Discord stays open and reconnects by itself.", "Birkaç saniyede kurulur. Proxy kısa süre yeniden başlar; Discord açık kalır ve kendiliğinden yeniden bağlanır." },
            ["action.InstallUpdate"] = new[] { "Install now", "Şimdi kur" },
            ["action.ReleaseNotes"] = new[] { "What's new", "Yenilikler" },
            ["action.Repair"] = new[] { "Repair", "Onar" },
            ["toast.updating"] = new[] { "Downloading the update", "Güncelleme indiriliyor" },
            ["toast.updated"] = new[] { "Updated to {0}", "{0} sürümüne güncellendi" },
            ["toast.updated.sub"] = new[] { "Your settings were kept", "Ayarlarınız korundu" },
            ["update.install.failed"] = new[] { "Couldn't install the update", "Güncelleme kurulamadı" },
            ["update.install.failed.sub"] = new[] { "The download page is open instead", "Bunun yerine indirme sayfası açıldı" },
            ["update.confirm"] = new[] { "Install version {0} now?\n\nThe app restarts; Discord stays open and reconnects.", "{0} sürümü şimdi kurulsun mu?\n\nUygulama yeniden başlar; Discord açık kalır ve yeniden bağlanır." },

            // Troubleshooting
            ["settings.trouble"] = new[] { "Troubleshooting", "Sorun giderme" },
            ["settings.trouble.hint"] = new[] { "Repair checks files, Discord and the connection. The report is saved to your desktop; send it when asking for help.", "Onar; dosyaları, Discord'u ve bağlantıyı kontrol eder. Rapor masaüstüne kaydedilir; yardım isterken onu gönderin." },
            ["settings.repair"] = new[] { "Repair", "Onar" },
            ["settings.report"] = new[] { "Create report", "Rapor oluştur" },
            ["report.building"] = new[] { "Collecting information…", "Bilgiler toplanıyor…" },
            ["report.saved"] = new[] { "Report saved to the desktop", "Rapor masaüstüne kaydedildi" },
            ["repair.title"] = new[] { "Repair", "Onar" },
            ["repair.running"] = new[] { "Checking…", "Kontrol ediliyor…" },
            ["repair.files"] = new[] { "Program files", "Program dosyaları" },
            ["repair.files.ok"] = new[] { "All files match the published versions", "Tüm dosyalar yayınlanan sürümlerle aynı" },
            ["repair.files.okother"] = new[] { "All other files match the published versions", "Diğer tüm dosyalar yayınlanan sürümlerle aynı" },
            ["repair.files.kept"] = new[] { "version.dll: the local {0} is newer than the published {1} (kept)", "version.dll: yerel {0}, yayınlanan {1} sürümünden yeni (korundu)" },
            ["repair.files.fixed"] = new[] { "Restored {0} file(s)", "{0} dosya geri yüklendi" },
            ["repair.files.failed"] = new[] { "Couldn't restore: {0}", "Geri yüklenemedi: {0}" },
            ["repair.files.unverified"] = new[] { "Present, but the update server wasn't reachable to verify them", "Mevcut, ama doğrulamak için güncelleme sunucusuna ulaşılamadı" },
            ["repair.files.missing"] = new[] { "Missing and couldn't be downloaded: {0}", "Eksik ve indirilemedi: {0}" },
            ["repair.leftovers"] = new[] { "Leftover processes", "Kalan süreçler" },
            ["repair.leftovers.none"] = new[] { "None found", "Bulunmadı" },
            ["repair.leftovers.closed"] = new[] { "Closed {0}", "{0} tanesi kapatıldı" },
            ["repair.discord"] = new[] { "Discord and the proxy module", "Discord ve proxy modülü" },
            ["repair.discord.ok"] = new[] { "{0}: proxy module in place", "{0}: proxy modülü yerinde" },
            ["repair.discord.restarted"] = new[] { "{0}: proxy module updated, Discord will restart", "{0}: proxy modülü güncellendi, Discord yeniden başlatılacak" },
            ["repair.discord.failed"] = new[] { "{0}: couldn't install the proxy module", "{0}: proxy modülü kurulamadı" },
            ["repair.conn"] = new[] { "Connection", "Bağlantı" },
            ["repair.conn.ok"] = new[] { "Discord answers via {0}", "Discord {0} üzerinden yanıt veriyor" },
            ["repair.conn.failed"] = new[] { "Couldn't connect; see the card in the main window", "Bağlanılamadı; ana penceredeki karta bakın" },
            ["repair.summary.ok"] = new[] { "Everything looks good", "Her şey yolunda görünüyor" },
            ["repair.summary.issues"] = new[] { "Some problems remain; create a report and send it", "Bazı sorunlar sürüyor; bir rapor oluşturup gönderin" },
            ["btn.close"] = new[] { "Close", "Kapat" },

            // Remove from Discord (Settings → Troubleshooting)
            ["settings.remove"] = new[] { "Remove from Discord", "Discord'dan kaldır" },
            ["settings.remove.btn"] = new[] { "Remove", "Kaldır" },
            ["settings.remove.sub"] = new[] { "Deletes version.dll and undoes the shortcut and startup changes; do this before deleting the app", "version.dll'yi siler, kısayol ve başlangıç değişikliklerini geri alır; uygulamayı silmeden önce yapın" },
            ["remove.confirm.title"] = new[] { "Remove from Discord?", "Discord'dan kaldırılsın mı?" },
            ["remove.confirm.body"] = new[]
            {
                "Deletes version.dll from Discord's folders, puts Discord shortcuts back to normal and turns off starting with Windows.\n\nThe connection stops, and a running Discord is closed (it isn't reopened). Pressing Launch later puts the file back.",
                "Discord klasörlerinden version.dll silinir, Discord kısayolları eski haline getirilir ve Windows ile başlatma kapatılır.\n\nBağlantı kesilir, açık olan Discord kapatılır (yeniden açılmaz). Daha sonra Başlat'a basarsanız dosya geri konur."
            },
            ["remove.confirm.ok"] = new[] { "Remove", "Kaldır" },
            ["remove.title"] = new[] { "Remove from Discord", "Discord'dan kaldır" },
            ["remove.intro"] = new[] { "Undoes what the app changed outside its own folder. Discord itself stays installed.", "Uygulamanın kendi klasörü dışında yaptığı değişiklikleri geri alır. Discord'un kendisi kurulu kalır." },
            ["remove.step.conn"] = new[] { "Connection", "Bağlantı" },
            ["remove.conn.stopped"] = new[] { "Disconnected", "Bağlantı kesildi" },
            ["remove.conn.none"] = new[] { "Wasn't connected", "Bağlı değildi" },
            ["remove.step.dll"] = new[] { "version.dll in Discord", "Discord'daki version.dll" },
            ["remove.dll.done"] = new[] { "Removed from {0} folder(s)", "{0} klasörden silindi" },
            ["remove.dll.closed"] = new[] { "{0} was closed", "{0} kapatıldı" },
            ["remove.dll.none"] = new[] { "Not in any Discord folder", "Hiçbir Discord klasöründe yok" },
            ["remove.dll.noclient"] = new[] { "No Discord installation found", "Discord kurulumu bulunamadı" },
            ["remove.fail.inuse"] = new[] { "{0}: still in use; close Discord and try again", "{0}: hâlâ kullanımda; Discord'u kapatıp yeniden deneyin" },
            ["remove.fail.other"] = new[] { "{0}: {1}", "{0}: {1}" },
            ["remove.fail.restart"] = new[] { "Until it is deleted, the app copies version.dll back into Discord's newest version the next time it starts.", "Bu dosya silinene kadar uygulama bir sonraki açılışında version.dll'i Discord'un en yeni sürümüne geri kopyalar." },
            ["remove.step.leftalone"] = new[] { "Not ours, left alone", "Bizim değil, dokunulmadı" },
            ["remove.leftalone.notours"] = new[] { "{0}: a version.dll this app didn't install ({1})", "{0}: bu uygulamanın kurmadığı bir version.dll ({1})" },
            ["remove.leftalone.notdiscord"] = new[] { "{0}: folder without a Discord program ({1})", "{0}: Discord programı olmayan klasör ({1})" },
            ["remove.step.shortcuts"] = new[] { "Discord shortcuts", "Discord kısayolları" },
            ["remove.shortcuts.done"] = new[] { "{0} put back to normal", "{0} tanesi eski haline getirildi" },
            ["remove.shortcuts.none"] = new[] { "None started Discord through the proxy", "Hiçbiri Discord'u proxy ile açmıyordu" },
            ["remove.step.autostart"] = new[] { "Start with Windows", "Windows ile başlatma" },
            ["remove.autostart.done"] = new[] { "Turned off", "Kapatıldı" },
            ["remove.autostart.none"] = new[] { "Was already off", "Zaten kapalıydı" },
            ["remove.autostart.failed"] = new[] { "Couldn't remove the entry: {0}", "Kayıt silinemedi: {0}" },
            ["remove.summary.ok"] = new[] { "Removed from Discord", "Discord'dan kaldırıldı" },
            ["remove.summary.issues"] = new[] { "Some items couldn't be removed; see above", "Bazı öğeler kaldırılamadı; yukarıya bakın" },
            ["remove.summary.sub"] = new[] { "You can delete the app folder now. If you keep using the app, Launch puts the file back.", "Artık uygulama klasörünü silebilirsiniz. Uygulamayı kullanmaya devam ederseniz Başlat dosyayı geri koyar." },

            // Tray
            ["tray.launch"] = new[] { "Launch Discord", "Discord'u başlat" },
            ["tray.show"] = new[] { "Show", "Göster" },
            ["tray.exit"] = new[] { "Exit", "Çıkış" },
            ["tray.switch"] = new[] { "Switch to {0}", "{0} moduna geç" },

            // Dialogs
            ["warp.consent.title"] = new[] { "Cloudflare WARP", "Cloudflare WARP" },
            ["warp.consent.body"] = new[]
            {
                "WARP mode registers a free Cloudflare WARP device (via wgcf).\n\nThis requires accepting Cloudflare's terms:\nhttps://www.cloudflare.com/application/terms/\n\nDo you accept the terms and want to register?",
                "WARP modu ücretsiz bir Cloudflare WARP cihazı kaydeder (wgcf ile).\n\nBunun için Cloudflare'in koşullarını kabul etmeniz gerekir:\nhttps://www.cloudflare.com/application/terms/\n\nKoşulları kabul edip kayıt olmak istiyor musunuz?"
            },
            ["warp.consent.declined"] = new[] { "WARP needs Cloudflare's terms to be accepted", "WARP için Cloudflare koşullarının kabulü gerekiyor" },
            ["leftovers.body"] = new[]
            {
                "These processes from another DiscordProxifier copy are still running and block the proxy ports:\n\n{0}\n\nClose them now?",
                "Başka bir DiscordProxifier kopyasından kalan bu süreçler hâlâ çalışıyor ve proxy portlarını tutuyor:\n\n{0}\n\nŞimdi kapatılsın mı?"
            },
            ["instance.body"] = new[] { "Discord Proxifier is already running. Close the other one?", "Discord Proxifier zaten çalışıyor. Diğeri kapatılsın mı?" },

            // Settings
            ["settings.title"] = new[] { "Settings", "Ayarlar" },
            ["settings.autosave"] = new[] { "Changes are saved automatically", "Değişiklikler otomatik kaydedilir" },
            ["settings.general"] = new[] { "General", "Genel" },
            ["settings.language"] = new[] { "Language", "Dil" },
            ["settings.startup"] = new[] { "Start with Windows", "Windows ile başlat" },
            ["settings.launchafter"] = new[] { "Launch Discord after connecting", "Bağlandıktan sonra Discord'u başlat" },
            ["settings.shortcuts"] = new[] { "Keep proxified shortcuts up to date", "Proxy'li kısayolları güncel tut" },
            ["settings.warp"] = new[] { "WARP", "WARP" },
            ["settings.fallback"] = new[] { "Use Tor if WARP doesn't work", "WARP çalışmazsa Tor'u kullan" },
            ["settings.endpoint"] = new[] { "Custom endpoint", "Özel endpoint" },
            ["settings.endpoint.hint"] = new[] { "Optional, like 162.159.192.1:2408", "İsteğe bağlı, örneğin 162.159.192.1:2408" },
            ["settings.tor"] = new[] { "Tor", "Tor" },
            ["settings.bridges"] = new[] { "Bridges", "Köprüler (bridge)" },
            ["settings.bridges.hint"] = new[] { "One per line, from bridges.torproject.org", "Her satıra bir tane, bridges.torproject.org'dan" },
            ["settings.advanced"] = new[] { "Advanced", "Gelişmiş" },
            ["settings.port.http"] = new[] { "Discord port (HTTP)", "Discord portu (HTTP)" },
            ["settings.port.socks"] = new[] { "Backend port (SOCKS)", "Arka uç portu (SOCKS)" },
            ["settings.port.invalid"] = new[] { "Use a number from 1 to 65535", "1 ile 65535 arasında bir sayı girin" },
            ["settings.port.same"] = new[] { "The two ports must be different", "İki port farklı olmalı" },
            ["settings.endpoint.invalid"] = new[] { "Use host:port", "host:port biçiminde yazın" },
            ["settings.folder"] = new[] { "Open app folder", "Uygulama klasörünü aç" },
            ["settings.shortcut"] = new[] { "Create desktop shortcut", "Masaüstü kısayolu oluştur" },
            ["settings.shortcut.done"] = new[] { "Shortcut created", "Kısayol oluşturuldu" },

            // Logs
            ["logs.title"] = new[] { "Logs", "Loglar" },
            ["logs.copy"] = new[] { "Copy all", "Tümünü kopyala" },
            ["logs.copied"] = new[] { "Copied", "Kopyalandı" },

            // Error card actions
            ["action.Retry"] = new[] { "Try again", "Tekrar dene" },
            ["action.SwitchMode"] = new[] { "Use {0}", "{0} kullan" },
            ["action.OpenSettings"] = new[] { "Settings", "Ayarlar" },
            ["action.AddBridges"] = new[] { "Add bridges", "Köprü ekle" },
            ["action.ChangeEndpoint"] = new[] { "Change endpoint", "Endpoint değiştir" },
            ["action.KillLeftovers"] = new[] { "Close leftovers", "Kalanları kapat" },
            ["action.OpenLogs"] = new[] { "Logs", "Loglar" },
            ["action.OpenFolder"] = new[] { "Open folder", "Klasörü aç" },
            ["action.BrowseDiscord"] = new[] { "Choose folder", "Klasör seç" },
            ["action.RescanDiscord"] = new[] { "Scan again", "Yeniden tara" },
            ["action.RetryDll"] = new[] { "Try again", "Tekrar dene" },

            // Error catalog: title / description
            ["DP-101.t"] = new[] { "Port in use", "Port kullanımda" },
            ["DP-101.d"] = new[] { "Port {0} is used by another program. Usually it's a leftover from an older DiscordProxifier copy.", "{0} numaralı portu başka bir program kullanıyor. Genellikle eski bir DiscordProxifier kopyasından kalan bir süreçtir." },
            ["DP-102.t"] = new[] { "Local proxy didn't start", "Yerel proxy başlamadı" },
            ["DP-102.d"] = new[] { "The app couldn't open its local proxy on port {0}. Another program may be using it; change the port in Settings → Advanced.", "Uygulama yerel proxy'sini {0} portunda açamadı. Portu başka bir program kullanıyor olabilir; Ayarlar → Gelişmiş'ten portu değiştirin." },
            ["DP-103.t"] = new[] { "A required file is missing", "Gerekli bir dosya eksik" },
            ["DP-103.d"] = new[] { "{0} wasn't found. Copy the Data folder next to the app again.", "{0} bulunamadı. Data klasörünü uygulamanın yanına yeniden kopyalayın." },
            ["DP-201.t"] = new[] { "Couldn't reach the Tor network", "Tor ağına ulaşılamadı" },
            ["DP-201.d"] = new[] { "Tor didn't finish connecting in time. This network may block Tor; adding bridges usually fixes it.", "Tor bağlantıyı zamanında tamamlayamadı. Bu ağ Tor'u engelliyor olabilir; köprü (bridge) eklemek genellikle çözer." },
            ["DP-202.t"] = new[] { "Tor stopped unexpectedly", "Tor beklenmedik şekilde durdu" },
            ["DP-202.d"] = new[] { "The Tor process exited while connecting. The logs show the reason.", "Tor süreci bağlanırken kapandı. Sebebi loglarda görünür." },
            ["progress.warp.scan"] = new[] { "Looking for a WARP address that works · {0}/{1}", "Çalışan bir WARP adresi aranıyor · {0}/{1}" },
            ["toast.warp.found"] = new[] { "Found a WARP address that works", "Çalışan bir WARP adresi bulundu" },
            ["settings.warp.scan"] = new[] { "Scan for another address if WARP is blocked", "WARP engellenirse başka adres tara" },
            ["settings.warp.scan.sub"] = new[] { "Tries Cloudflare's other WARP addresses and ports; the one that works is kept", "Cloudflare'in diğer WARP adres ve portlarını dener; çalışan saklanır" },
            ["settings.warp.found"] = new[] { "Found automatically: {0}", "Otomatik bulunan: {0}" },
            ["settings.warp.rescan"] = new[] { "Forget", "Unut" },
            ["dl.title"] = new[] { "Downloads", "İndirmeler" },
            ["dl.tab.attach"] = new[] { "Attachments", "Ekler" },
            ["dl.tab.install"] = new[] { "Install Discord", "Discord'u kur" },
            ["dl.attach.intro"] = new[] { "Paste links to files and images shared in Discord. They download through the connected route into your Downloads folder. Only Discord links are accepted.", "Discord'da paylaşılan dosya ve görsellerin bağlantılarını yapıştırın. Bağlı yol üzerinden İndirilenler klasörüne inerler. Yalnızca Discord bağlantıları kabul edilir." },
            ["dl.download"] = new[] { "Download", "İndir" },
            ["dl.openfolder"] = new[] { "Downloads folder", "İndirilenler klasörü" },
            ["dl.clear"] = new[] { "Clear finished", "Bitenleri temizle" },
            ["dl.showfolder"] = new[] { "Show in folder", "Klasörde göster" },
            ["dl.cancel"] = new[] { "Cancel", "İptal" },
            ["dl.refused"] = new[] { "{0} link(s) skipped: not Discord links", "{0} bağlantı atlandı: Discord bağlantısı değil" },
            ["dl.state.queued"] = new[] { "Waiting", "Sırada" },
            ["dl.state.progress"] = new[] { "{0} of {1} · {2}/s", "{0} / {1} · {2}/sn" },
            ["dl.state.progress.nototal"] = new[] { "{0} · {1}/s", "{0} · {1}/sn" },
            ["dl.state.done"] = new[] { "Done · {0}", "Bitti · {0}" },
            ["dl.state.program"] = new[] { "a program: open it only if you trust the sender", "bir program: yalnızca gönderene güveniyorsanız açın" },
            ["dl.install.intro"] = new[] { "For someone who doesn't have Discord yet: downloads the official installer through the connected route, checks that Discord signed it, installs it and starts Discord through the proxy.", "Discord'u henüz olmayanlar için: resmi kurulum dosyasını bağlı yol üzerinden indirir, Discord imzasını denetler, kurar ve Discord'u proxy üzerinden açar." },
            ["dl.install.channel"] = new[] { "Stable is the normal Discord. PTB and Canary are test versions.", "Stable normal Discord'dur. PTB ve Canary test sürümleridir." },
            ["dl.install.go"] = new[] { "Download and install", "İndir ve kur" },
            ["dl.install.done"] = new[] { "Discord is installed and started through the proxy.", "Discord kuruldu ve proxy üzerinden açıldı." },
            ["dl.step.downloading"] = new[] { "Downloading the installer", "Kurulum dosyası indiriliyor" },
            ["dl.step.checking"] = new[] { "Checking Discord's signature", "Discord imzası denetleniyor" },
            ["dl.step.installing"] = new[] { "Installing (follow the installer window)", "Kuruluyor (kurulum penceresini izleyin)" },
            ["dl.step.starting"] = new[] { "Starting Discord through the proxy", "Discord proxy üzerinden açılıyor" },
            ["tray.downloads"] = new[] { "Downloads…", "İndirmeler…" },
            ["dl.err.notdiscord"] = new[] { "Only Discord links can be downloaded here", "Burada yalnızca Discord bağlantıları indirilebilir" },
            ["dl.err.offline"] = new[] { "Connect first: downloads go through the connected route", "Önce bağlanın: indirmeler bağlı yol üzerinden yapılır" },
            ["dl.err.expired"] = new[] { "The link has expired. Copy it again in Discord and paste the new one", "Bağlantının süresi dolmuş. Discord'dan yeniden kopyalayıp yeni bağlantıyı yapıştırın" },
            ["dl.err.redirect"] = new[] { "Refused: the link leads outside Discord", "Reddedildi: bağlantı Discord dışına yönleniyor" },
            ["dl.err.http"] = new[] { "Discord answered HTTP {0}", "Discord HTTP {0} ile yanıt verdi" },
            ["dl.err.helper"] = new[] { "The Direct route can't carry downloads right now (no helper route, DP-603). Switch to WARP or Tor and try again", "Doğrudan yol şu an indirmeleri taşıyamıyor (yardımcı yol yok, DP-603). WARP'a ya da Tor'a geçip yeniden deneyin" },
            ["dl.err.timeout"] = new[] { "The download stopped: the route is slow or down. Try again", "İndirme durdu: yol yavaş ya da kopuk. Yeniden deneyin" },
            ["dl.err.disk"] = new[] { "Couldn't save the file (disk full or no permission)", "Dosya kaydedilemedi (disk dolu ya da izin yok)" },
            ["dl.err.signature"] = new[] { "Refused: the downloaded installer is not signed by Discord", "Reddedildi: indirilen kurulum dosyası Discord imzalı değil" },
            ["dl.err.installtimeout"] = new[] { "The installer finished but Discord didn't appear. Try again", "Kurulum bitti ama Discord görünmedi. Yeniden deneyin" },
            ["dl.err.installfailed"] = new[] { "The installer stopped without installing Discord (code {0})", "Kurulum Discord'u kurmadan durdu (kod {0})" },
            ["dl.err.launch"] = new[] { "Discord is installed, but it couldn't be started through the proxy. Use Launch in the main window", "Discord kuruldu ama proxy üzerinden açılamadı. Ana penceredeki Başlat'ı kullanın" },
            ["dl.canceled"] = new[] { "Canceled", "İptal edildi" },
            ["DP-203.t"] = new[] { "Tor couldn't connect, even with bridges", "Tor köprülerle de bağlanamadı" },
            ["DP-203.d"] = new[] { "Tor and its built-in bridges (obfs4, snowflake, meek) didn't get through on this network. Try another route, or add bridges from bridges.torproject.org.", "Tor ve yerleşik köprüleri (obfs4, snowflake, meek) bu ağda geçemedi. Başka bir yol deneyin ya da bridges.torproject.org'dan köprü ekleyin." },
            ["settings.tor.auto"] = new[] { "Try built-in bridges if Tor is blocked", "Tor engellenirse yerleşik köprüleri dene" },
            ["settings.tor.auto.sub"] = new[] { "Tor's own bridges (obfs4, snowflake, meek); the one that works is remembered", "Tor'un kendi köprüleri (obfs4, snowflake, meek); çalışan hatırlanır" },
            ["settings.tor.auto.using"] = new[] { "Last worked with: {0} bridges", "Son çalışan: {0} köprüleri" },
            ["DP-301.t"] = new[] { "WARP registration failed", "WARP kaydı yapılamadı" },
            ["DP-301.d"] = new[] { "Cloudflare's registration service couldn't be reached. It may be blocked on this network.", "Cloudflare'in kayıt servisine ulaşılamadı. Bu ağda engelli olabilir." },
            ["DP-302.t"] = new[] { "WARP can't reach Discord", "WARP Discord'a ulaşamıyor" },
            ["DP-302.d"] = new[] { "The WARP tunnel works but traffic doesn't get through. A brand-new WARP account can take a few minutes to activate; try again shortly.", "WARP tüneli kuruldu ama trafik geçmiyor. Yeni açılan WARP hesaplarının etkinleşmesi birkaç dakika sürebilir; biraz sonra tekrar deneyin." },
            ["DP-303.t"] = new[] { "WARP is blocked on this network", "WARP bu ağda engelli" },
            ["DP-303.d"] = new[] { "Cloudflare's WARP server never answered. Your provider probably blocks it; another endpoint may work.", "Cloudflare'in WARP sunucusu hiç yanıt vermedi. Sağlayıcınız büyük ihtimalle engelliyor; başka bir endpoint işe yarayabilir." },
            ["DP-401.t"] = new[] { "Discord isn't reachable", "Discord'a ulaşılamıyor" },
            ["DP-401.d"] = new[] { "The proxy is running but Discord didn't answer ({0}).", "Proxy çalışıyor ama Discord yanıt vermedi ({0})." },
            ["DP-402.t"] = new[] { "Discord refused this route", "Discord bu çıkışı reddetti" },
            ["DP-402.d"] = new[] { "Discord answered {0}: the current exit is blocked or rate-limited. Reconnecting picks a new one.", "Discord {0} yanıtı verdi: mevcut çıkış noktası engellenmiş ya da sınırlanmış. Yeniden bağlanmak yeni bir çıkış seçer." },
            ["DP-601.t"] = new[] { "Direct route is blocked", "Doğrudan yol engelli" },
            ["DP-601.d"] = new[] { "Your provider stopped the connection even with the split trick. It may block by address or detect the trick; WARP or Tor still work.", "Sağlayıcınız bölme hilesine rağmen bağlantıyı kesti. Adres bazlı engelliyor ya da hileyi tanıyor olabilir; WARP veya Tor yine çalışır." },
            ["DP-602.t"] = new[] { "Secure DNS isn't reachable", "Şifreli DNS'e ulaşılamıyor" },
            ["DP-602.d"] = new[] { "The direct route needs DNS over HTTPS (Cloudflare or Google) because the provider's DNS gives fake answers for Discord. None of them answered.", "Doğrudan yol, sağlayıcının DNS'i Discord için sahte cevap verdiğinden şifreli DNS (Cloudflare veya Google) kullanır. Hiçbiri yanıt vermedi." },
            ["DP-201.own.t"] = new[] { "Your Tor bridges didn't connect", "Tor köprüleriniz bağlanamadı" },
            ["DP-201.own.d"] = new[] { "Tor tried only the bridges set in Settings and made no progress. They may be offline or blocked; replace them with fresh ones from bridges.torproject.org, or use another route.", "Tor yalnızca Ayarlar'daki köprüleri denedi ve ilerleyemedi. Köprüler kapalı ya da engelli olabilir; bridges.torproject.org'dan yenileriyle değiştirin ya da başka bir yol kullanın." },
            ["DP-603.t"] = new[] { "Discord's updater can't connect", "Discord güncelleyicisi bağlanamıyor" },
            ["DP-603.d"] = new[] { "Chat, images and voice work on the Direct route. Discord's updater needs a second route (WARP or Tor), and none got through, so Discord may stay on \"Checking for updates\" the next time it starts. Tor bridges usually fix this.", "Sohbet, görseller ve ses Doğrudan yolda çalışıyor. Discord güncelleyicisi ikinci bir yola (WARP veya Tor) ihtiyaç duyuyor ve hiçbiri geçemedi; Discord bir sonraki açılışında güncelleme denetiminde takılı kalabilir. Tor köprüleri genellikle çözer." },
            ["DP-603.own.d"] = new[] { "Chat, images and voice work on the Direct route. Discord's updater needs a second route: your Tor bridges didn't connect, and for the updater alone the app also tried Tor's built-in bridges, without luck. Discord may stay on \"Checking for updates\" the next time it starts. Replace the bridges with fresh ones from bridges.torproject.org.", "Sohbet, görseller ve ses Doğrudan yolda çalışıyor. Discord güncelleyicisi ikinci bir yola ihtiyaç duyuyor: Tor köprüleriniz bağlanamadı, uygulama yalnızca güncelleyici için Tor'un yerleşik köprülerini de denedi ama olmadı. Discord bir sonraki açılışında güncelleme denetiminde takılı kalabilir. Köprüleri bridges.torproject.org'dan yenileriyle değiştirin." },
            ["DP-603.ownonly.d"] = new[] { "Chat, images and voice work on the Direct route. Discord's updater needs a second route, and your Tor bridges didn't connect. Discord may stay on \"Checking for updates\" the next time it starts. Replace the bridges with fresh ones from bridges.torproject.org.", "Sohbet, görseller ve ses Doğrudan yolda çalışıyor. Discord güncelleyicisi ikinci bir yola ihtiyaç duyuyor ve Tor köprüleriniz bağlanamadı. Discord bir sonraki açılışında güncelleme denetiminde takılı kalabilir. Köprüleri bridges.torproject.org'dan yenileriyle değiştirin." },
            ["status.sub.helper"] = new[] { "Chat works · Discord's updater can't connect", "Sohbet çalışıyor · Discord güncelleyicisi bağlanamıyor" },
            ["helper.tor.builtin"] = new[] { "Tor (built-in bridges)", "Tor (yerleşik köprüler)" },
            ["toast.helper.ok"] = new[] { "Discord's updater can connect again", "Discord güncelleyicisi yeniden bağlanabiliyor" },
            ["toast.helper.ok.sub"] = new[] { "Through {0}", "{0} üzerinden" },
            ["toast.helper.retry"] = new[] { "Looking for a route for Discord's updater", "Discord güncelleyicisi için yol aranıyor" },
            ["toast.helper.busy"] = new[] { "Already looking for a route for Discord's updater", "Discord güncelleyicisi için zaten yol aranıyor" },
            ["toast.helper.pending"] = new[] { "The route for Discord's updater is still starting", "Discord güncelleyicisinin yolu hâlâ hazırlanıyor" },
            ["toast.discord.helper"] = new[] { "Discord launched, but its updater can't connect", "Discord başlatıldı, ama güncelleyicisi bağlanamıyor" },
            ["toast.discord.helper.sub"] = new[] { "It may stay on \"Checking for updates\"; see the warning in the window", "Güncelleme denetiminde takılı kalabilir; penceredeki uyarıya bakın" },
            ["action.RetryHelper"] = new[] { "Try again", "Tekrar dene" },
            ["action.EditBridges"] = new[] { "Edit bridges", "Köprüleri düzenle" },
            ["DP-700.t"] = new[] { "No route works", "Hiçbir yol çalışmadı" },
            ["DP-700.d"] = new[] { "Direct, WARP and Tor all failed on this network ({0}). Tor bridges usually help; the logs show each attempt.", "Bu ağda Doğrudan, WARP ve Tor'un hepsi başarısız oldu ({0}). Tor köprüleri genellikle işe yarar; her deneme loglarda görünür." },
            ["DP-700.own.d"] = new[] { "Direct, WARP and Tor all failed on this network ({0}), and Tor used only your bridges. Replace them with fresh ones from bridges.torproject.org; the logs show each attempt.", "Bu ağda Doğrudan, WARP ve Tor'un hepsi başarısız oldu ({0}); Tor yalnızca sizin köprülerinizi kullandı. Köprüleri bridges.torproject.org'dan yenileriyle değiştirin; her deneme loglarda görünür." },
            ["DP-501.t"] = new[] { "Discord wasn't found", "Discord bulunamadı" },
            ["DP-501.d"] = new[] { "No Discord installation was found. Install Discord, or choose its folder if it's in a custom location.", "Discord kurulumu bulunamadı. Discord'u kurun ya da farklı bir yerdeyse klasörünü seçin." },
            ["DP-502.t"] = new[] { "Proxy module unavailable", "Proxy modülü alınamadı" },
            ["DP-502.d"] = new[] { "version.dll is missing and couldn't be downloaded from the update server, so Discord's updater can't use the proxy.", "version.dll eksik ve güncelleme sunucusundan indirilemedi; bu yüzden Discord güncelleyicisi proxy'yi kullanamıyor." },
            ["DP-503.t"] = new[] { "Couldn't launch Discord", "Discord başlatılamadı" },
            ["DP-503.d"] = new[] { "{0}", "{0}" },
        };
    }
}
