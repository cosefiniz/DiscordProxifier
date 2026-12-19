# Discord Proxifier

Makes the Discord desktop app work where Discord is blocked, using one of three routes: **Direct**, **Cloudflare WARP** or **Tor**. Voice, video and streaming keep going direct.

Based on [s0rp/DiscordProxifier](https://github.com/s0rp/DiscordProxifier). Since v4 the `version.dll` that lets Discord's updater use the proxy is our own, built from source in this repo (`native/version-proxy`, with [Microsoft Detours](https://github.com/microsoft/Detours)); earlier versions used the one from [aiqinxuancai/discord-proxy](https://github.com/aiqinxuancai/discord-proxy).

## Use

1. Download the zip from [Releases](../../releases/latest) and extract it anywhere.
2. Run `DiscordProxifier.exe`. It connects on its own; press **Launch** to open Discord.

| Route | How it works | Speed |
|---|---|---|
| **Direct** | No server in between: names are resolved over encrypted DNS and the first TLS packet is split so the provider's filter can't read the site name | fastest |
| **WARP** | Cloudflare's free WARP tunnel | fast; some providers block it |
| **Tor** | The Tor network | slower; works almost everywhere |

With **Pick the fastest working route** on (default), the app tries Direct, then WARP, then Tor, and remembers what worked. It reconnects by itself after sleep, a network change or a dropped connection, and on Tor it asks for a new exit when Discord refuses the current one. Language: English or Türkçe in Settings.

**When a route is blocked (v4).** If Tor can't connect, the app tries Tor's own built-in bridges (obfs4, snowflake, meek) and remembers the one that works. If WARP gets no answer, it scans Cloudflare's other WARP addresses and ports and keeps the one that works. Both can be turned off in **Settings → Connection**.

**Downloads (v4.2).** Files and images shared in Discord chats sometimes don't open in the browser, because the proxy only covers the Discord app. Press **Downloads** in the toolbar (or **Downloads…** in the tray menu; in the Classic look it is the download icon in the bottom bar), paste one or more Discord links and they download through the connected route into your Downloads folder. Only Discord's own links are accepted (`discord.com`, `discordapp.com`, `discordapp.net`, `discord.media`); attachment links expire after a while, so copy a fresh one from Discord if a download says so. Programs are saved but never opened by the app. The **Install Discord** tab is for someone who doesn't have Discord yet: it downloads the official installer through the route, checks that Discord Inc. signed it, installs it and starts Discord through the proxy.

**Look (v3).** The app uses the **Liquid Glass** style: translucent glass panes over a softly moving background. In **Settings → Appearance** you can pick the background tone (**Light**, **Mixed** or **Dark**, changes right away) or switch back to the **Classic** look of 2.x (the app restarts). Nothing extra needs to be installed. The background only moves while you use the window, so the app costs no CPU when idle or in the tray. With Windows' transparency effects off, the glass becomes solid.

## Kullanım (TR)

1. [Releases](../../releases/latest) sayfasından zip'i indirip bir klasöre çıkarın.
2. `DiscordProxifier.exe`'yi açın. Kendiliğinden bağlanır; Discord'u açmak için **Başlat**'a basın.

| Yol | Nasıl çalışır | Hız |
|---|---|---|
| **Doğrudan** | Araya sunucu girmez: adresler şifreli DNS ile bulunur, ilk TLS paketi bölünür; sağlayıcının filtresi site adını okuyamaz | en hızlı |
| **WARP** | Cloudflare'in ücretsiz WARP tüneli | hızlı; bazı sağlayıcılar engelliyor |
| **Tor** | Tor ağı | daha yavaş; hemen her yerde çalışır |

**Çalışan en hızlı yolu otomatik seç** açıkken (varsayılan) uygulama önce Doğrudan'ı, sonra WARP'ı, sonra Tor'u dener ve çalışanı hatırlar. Uykudan uyanınca, ağ değişince ya da bağlantı koptuğunda kendiliğinden yeniden bağlanır; Tor'da Discord çıkış noktasını reddederse yenisini ister. Dil Ayarlar'dan Türkçe yapılabilir.

**Bir yol engelliyse (v4).** Tor bağlanamazsa uygulama Tor'un kendi yerleşik köprülerini (obfs4, snowflake, meek) dener ve çalışanı hatırlar. WARP yanıt vermezse Cloudflare'in diğer WARP adres ve portlarını tarar, çalışanı saklar. İkisi de **Ayarlar → Bağlantı**'dan kapatılabilir.

**İndirmeler (v4.2).** Discord sohbetlerinde paylaşılan dosya ve görseller bazen tarayıcıda açılmaz, çünkü proxy yalnızca Discord uygulamasını kapsar. Araç çubuğundaki **İndirmeler**'e basın (ya da tepsi menüsünde **İndirmeler…**; Klasik görünümde alt çubuktaki indirme simgesi), bir ya da daha fazla Discord bağlantısı yapıştırın; dosyalar bağlı yol üzerinden İndirilenler klasörüne iner. Yalnızca Discord'un kendi bağlantıları kabul edilir (`discord.com`, `discordapp.com`, `discordapp.net`, `discord.media`); ek bağlantılarının süresi bir süre sonra dolar, indirme bunu söylerse Discord'dan yeni bağlantı kopyalayın. Programlar kaydedilir ama uygulama onları asla açmaz. **Discord'u kur** sekmesi Discord'u henüz olmayanlar içindir: resmi kurulum dosyasını yol üzerinden indirir, Discord Inc. imzasını denetler, kurar ve Discord'u proxy üzerinden açar.

**Görünüm (v3).** Uygulama **Liquid Glass** stilini kullanır: yavaşça hareket eden bir arka plan üzerinde yarı saydam cam paneller. **Ayarlar → Görünüm**'den arka plan tonunu seçebilirsiniz (**Açık**, **Karışık** veya **Koyu**; hemen değişir) ya da 2.x'teki **Klasik** görünüme dönebilirsiniz (uygulama yeniden başlar). Ek bir şey kurmanız gerekmez. Arka plan yalnızca pencereyi kullanırken hareket eder; uygulama boştayken ya da tepsideyken işlemci harcamaz. Windows'ta saydamlık efektleri kapalıysa cam düz renge döner.

## Good to know

The app shows these points once when you first start it.

- **It doesn't hide who you are.** It only gets Discord past a block; it is not an anonymity tool. On the **Direct** route your IP address isn't hidden at all.
- **Calls connect directly.** Voice, video and screen share never go through the proxy.
- **Discord may ask you to verify.** On **Tor**, and sometimes on **WARP**, Discord can find the login unusual, ask for phone or e-mail verification, or lock the account for a while.
- **A small file in Discord's folder.** `version.dll` lets Discord's updater use the proxy. Discord doesn't endorse this, and antivirus software may warn about it (see below). Remove it any time: **Settings → Troubleshooting → Remove from Discord**.
- **The local proxy has no password.** It listens only on this computer (`127.0.0.1`), so other programs on the same PC could use it while the app is connected.

## Bilmeniz gerekenler

Uygulama bunları ilk açılışta bir kez gösterir.

- **Kimliğinizi gizlemez.** Yalnızca Discord'un engeli aşmasını sağlar; bir anonimlik aracı değildir. **Doğrudan** yolunda IP adresiniz hiç gizlenmez.
- **Aramalar doğrudan bağlanır.** Ses, görüntü ve ekran paylaşımı hiçbir zaman proxy'den geçmez.
- **Discord doğrulama isteyebilir.** **Tor**'da, bazen de **WARP**'ta Discord girişi olağandışı bulabilir; telefon ya da e-posta doğrulaması isteyebilir veya hesabı bir süre kilitleyebilir.
- **Discord klasöründe küçük bir dosya.** `version.dll`, Discord'un güncelleyicisinin proxy'yi kullanmasını sağlar. Discord bunu onaylamaz; antivirüs programları uyarı verebilir (aşağıya bakın). İstediğiniz zaman kaldırabilirsiniz: **Ayarlar → Sorun giderme → Discord'dan kaldır**.
- **Yerel proxy'nin parolası yoktur.** Yalnızca bu bilgisayarda (`127.0.0.1`) dinler; uygulama bağlıyken aynı bilgisayardaki başka programlar da onu kullanabilir.

## If Windows Security or your antivirus blocks it

**Why it happens.** To make Discord's built-in updater use the proxy, the app places a small `version.dll` into Discord's folder, and Discord loads it at startup (DLL hijacking with [Microsoft Detours](https://github.com/microsoft/Detours) hooks; since v4 our own, built from the source in `native/version-proxy`). Malware uses the same technique, so antivirus software may flag or quarantine `DiscordProxifier.exe`, the files in `Data\`, or `version.dll` inside Discord's folder. The exe is also unsigned, so SmartScreen may warn on first launch.

**Symptoms:** the exe or files in `Data\` disappear after extracting, Windows Security reports a threat, the app shows `DP-103` / `DP-502`, or Discord hangs on "Starting" again.

**What to do, in this order:**

1. **Make sure your copy is genuine.** Only use the zip from this repo's [Releases](../../releases/latest) page. Don't add exclusions for a copy you got from anywhere else.
2. **Restore the file.** Windows Security → Virus & threat protection → Protection history → open the entry → Actions → **Allow on device** (or **Restore**).
3. **Exclude only this app.** Windows Security → Virus & threat protection → *Virus & threat protection settings* → Manage settings → Exclusions → Add or remove exclusions → Add an exclusion:
   - **Folder:** the folder you extracted the zip into, e.g. `C:\Tools\DiscordProxifier-v2.0.2`
   - **Process:** `DiscordProxifier.exe`
   - Only if `version.dll` keeps being removed from Discord: **File** → `%LOCALAPPDATA%\Discord\app-<version>\version.dll` (the newest `app-*` folder).

   Or, in PowerShell run as administrator (adjust the path):
   ```powershell
   Add-MpPreference -ExclusionPath "C:\Tools\DiscordProxifier-v2.0.2"
   Add-MpPreference -ExclusionProcess "DiscordProxifier.exe"
   ```
   With another antivirus, use its "exclusions" / "trusted applications" setting for the same folder and process.
4. **Report the false positive** so it gets fixed for everyone: [Microsoft file submission](https://www.microsoft.com/en-us/wdsi/filesubmission) (choose "Incorrectly detected as malware").

Don't turn your antivirus off. Excluding just this folder is enough. Remove the exclusion if you stop using the app.

## Windows Güvenliği veya antivirüs engellerse

**Neden oluyor?** Uygulama, Discord'un kendi güncelleyicisinin de proxy'yi kullanabilmesi için Discord klasörüne küçük bir `version.dll` koyuyor; Discord açılırken bu dosyayı yüklüyor. v4'ten itibaren bu DLL bizim, bu repodaki kaynaktan (`native/version-proxy`) derleniyor; teknik adı DLL hijacking'dir ve [Microsoft Detours](https://github.com/microsoft/Detours) kancaları kullanır. Zararlı yazılımlar da aynı tekniği kullandığı için antivirüsler şunları işaretleyebilir ya da karantinaya alabilir:
- `DiscordProxifier.exe`,
- `Data\` klasöründeki dosyalar,
- Discord klasöründeki `version.dll`.

Exe dijital olarak imzalı olmadığı için SmartScreen de ilk açılışta uyarı gösterebilir.

**Belirtiler:**
- Zip'ten çıkardıktan sonra exe ya da `Data\` içindeki dosyalar kayboluyor.
- Windows Güvenliği bir tehdit bildiriyor.
- Uygulama `DP-103` / `DP-502` hatası veriyor.
- Discord yine "Starting" ekranında takılıyor.

**Sırasıyla yapın:**

1. **Kopyanızın orijinal olduğundan emin olun.** Yalnızca bu reponun [Releases](../../releases/latest) sayfasındaki zip'i kullanın. Başka bir yerden gelen kopya için dışlama eklemeyin.
2. **Dosyayı geri yükleyin.** Windows Güvenliği → Virüs ve tehdit koruması → Koruma geçmişi → kaydı açın → Eylemler → **Cihazda izin ver** (ya da **Geri yükle**).
3. **Yalnızca bu uygulamayı dışlayın.** Windows Güvenliği → Virüs ve tehdit koruması → *Virüs ve tehdit koruması ayarları* → Ayarları yönet → Dışlamalar → Dışlama ekle veya kaldır → Dışlama ekle:
   - **Klasör:** zip'i çıkardığınız klasör, örneğin `C:\Tools\DiscordProxifier-v2.0.2`
   - **İşlem:** `DiscordProxifier.exe`
   - Yalnızca `version.dll` Discord klasöründen silinmeye devam ederse: **Dosya** → `%LOCALAPPDATA%\Discord\app-<sürüm>\version.dll` (en yeni `app-*` klasörü).

   Ya da yönetici olarak açılmış PowerShell'de (yolu kendinize göre düzeltin):
   ```powershell
   Add-MpPreference -ExclusionPath "C:\Tools\DiscordProxifier-v2.0.2"
   Add-MpPreference -ExclusionProcess "DiscordProxifier.exe"
   ```
   Başka bir antivirüs kullanıyorsanız, aynı klasör ve işlem için onun "dışlamalar" ya da "güvenilen uygulamalar" ayarını kullanın.
4. **Yanlış alarmı bildirin**; düzeltilirse herkes için çözülür: [Microsoft dosya gönderimi](https://www.microsoft.com/en-us/wdsi/filesubmission) ("Incorrectly detected as malware" seçeneği).

Antivirüsünüzü kapatmayın; yalnızca bu klasörü dışlamak yeterli. Uygulamayı kullanmayı bıraktığınızda dışlamayı kaldırın.

## Uninstall

1. In the app: **Settings → Troubleshooting → Remove from Discord**. It disconnects, closes Discord if it is running, deletes `version.dll` from every Discord `app-*` folder, puts Discord shortcuts back to normal and turns off starting with Windows.
2. Close the app (tray icon → Exit) and delete its folder.
3. Remove the antivirus exclusion if you added one.

**If the app folder is already deleted**, do it by hand:
- Close Discord and delete `version.dll` from `%LOCALAPPDATA%\Discord\app-*` (every `app-*` folder; also `DiscordPTB` / `DiscordCanary` if you use them). Discord itself doesn't ship a `version.dll` there.
- Task Manager → **Startup** → disable the app's entry (once the exe is gone it may show only as "Program"). To remove it completely, delete the value `Discord Unblocker Made By Srp` under `HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Run` in Registry Editor.
- Remove the antivirus exclusion.

## Kaldırma

1. Uygulamada: **Ayarlar → Sorun giderme → Discord'dan kaldır**. Bağlantıyı keser, açıksa Discord'u kapatır, tüm Discord `app-*` klasörlerinden `version.dll`'yi siler, Discord kısayollarını eski haline getirir ve Windows ile başlatmayı kapatır.
2. Uygulamayı kapatın (tepsi simgesi → Çıkış) ve klasörünü silin.
3. Eklediyseniz antivirüs dışlamasını kaldırın.

**Uygulama klasörü zaten silindiyse** elle yapın:
- Discord'u kapatın ve `%LOCALAPPDATA%\Discord\app-*` klasörlerinin hepsinden `version.dll`'yi silin (kullanıyorsanız `DiscordPTB` / `DiscordCanary` için de). Discord'un kendisi oraya `version.dll` koymaz.
- Görev Yöneticisi → **Başlangıç** → uygulamanın kaydını devre dışı bırakın (exe silindiyse yalnızca "Program" olarak görünebilir). Tamamen kaldırmak için Kayıt Defteri Düzenleyicisi'nde `HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Run` altındaki `Discord Unblocker Made By Srp` değerini silin.
- Antivirüs dışlamasını kaldırın.

## Updates

The app reads [`dist/manifest.json`](dist/manifest.json) from this repo and installs files only when their SHA256 matches. version.dll updates automatically; Tor updates from **Settings → Update Tor**; a new app version shows a card with **Install now**, which downloads the exe from the GitHub release, checks it, swaps it in and restarts (Discord stays open). It checks at startup, every 6 hours while running, and when opened from the tray if the last check is over an hour old.

If something doesn't work: **Settings → Troubleshooting → Repair** checks the files, Discord and the connection and fixes what it can; **Create report** saves a text file to the desktop that shows what your provider blocks. Send that file when asking for help (personal paths and keys are not included).

Maintainer scripts (PowerShell, in `tools/`):

| Script | Does |
|---|---|
| `update-tor.ps1` | Latest Tor Expert Bundle from dist.torproject.org, checked against Tor's GPG-signed checksum list (key pinned in `tools/tor-browser-signing-key.asc`), repacked into `dist/Tor.zip`; also writes the GPL/LGPL source archive `out/tor-bundle-sources-<version>.zip`. `-VerifyOnly` leaves `dist/` alone, `-RefreshKey` updates the key file |
| `update-bridges.ps1` | Tor's built-in bridges (Tor Project's Moat API) into `dist/bridges.json` |
| `update-manifest.ps1` | Rebuilds `dist/manifest.json` (run after changing anything in `dist/`) |
| `../native/version-proxy/build.ps1 -Dist` | Builds our version.dll (x86 + x64) into `dist/` and sets `dist/DllVer`; `test/run-tests.ps1` tests it |
| `build-package.ps1` | Builds the exe and the release zip into `out/` |

`update-tor.ps1` needs `gpg` and `git`; the `gpg` that comes with Git for Windows is enough. When Tor changes, attach `out/tor-bundle-sources-<version>.zip` to the GitHub release that ships the new `Tor.zip` (no new app release: the current latest one) before pushing `dist/`, and update the Tor sections of THIRD-PARTY-NOTICES.txt; the zip is the source offer for lyrebird/conjure-client.

After an update script: commit and push. New app version:

1. Bump `AssemblyVersion` / `AssemblyFileVersion` and run `build-package.ps1` (writes `out/DiscordProxifier-vX.Y.Z.zip` and `out/DiscordProxifier.exe`).
2. `gh release create vX.Y.Z out/DiscordProxifier-vX.Y.Z.zip out/DiscordProxifier.exe` — the bare exe is what in-app updates download.
3. `update-manifest.ps1 -App`, then commit and push. Push the manifest only after the release exists.

## Build

Visual Studio 2022 or its MSBuild, .NET Framework 4.7.2. `dotnet build` does not work (COM reference). The version.dll needs the MSVC C++ tools (`native/version-proxy/build.ps1`). The GitHub Actions workflow (`.github/workflows/build.yml`) builds both from source, tests the DLL and packages the release with SHA256 checksums.
