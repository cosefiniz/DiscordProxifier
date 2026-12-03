using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace DiscordUnblocker
{
    public enum ClientState
    {
        Stopped,
        RunningWithProxy,
        RunningDirect
    }

    public enum RemovalFailReason
    {
        InUse, // still locked after closing that install's Discord
        Other,
        NotOurs, // a version.dll this app didn't put there: left alone (not a failure)
        NotDiscordFolder // an app-* folder without a Discord exe: left alone (not a failure)
    }

    public class RemovalFailure
    {
        public string Client; // display name, may be null for an extra shortcut
        public string Path;
        public RemovalFailReason Reason;
        public string Message;
    }

    // What "Remove from Discord" did (DiscordClients.RemoveDlls / RestoreShortcuts).
    public class RemovalResult
    {
        public readonly List<string> DllsRemoved = new List<string>();
        public readonly List<RemovalFailure> DllFailures = new List<RemovalFailure>();
        public readonly List<string> ShortcutsRestored = new List<string>();
        public readonly List<RemovalFailure> ShortcutFailures = new List<RemovalFailure>();
        public readonly List<string> ClosedClients = new List<string>(); // installs whose Discord was closed
        // version.dll files that are not ours (or sit in a folder that isn't Discord's): untouched.
        public readonly List<RemovalFailure> LeftAlone = new List<RemovalFailure>();
    }

    // One Discord installation (stable, PTB, Canary, Development or a custom folder).
    public class DiscordClient
    {
        public string Key; // flavor for standard installs, "custom:<root>" for user-picked folders
        public string Flavor; // process / exe name without .exe, e.g. "DiscordPTB"
        public string DisplayName;
        public string RootDir; // e.g. %LOCALAPPDATA%\Discord
        public string ShortcutPath; // Start menu .lnk, may be null
        public string ShortcutArgs;
        public string LauncherPath; // what we start: shortcut target, new root launcher, or Update.exe

        public string ExeName => Flavor + ".exe";

        // Squirrel's Update.exe only forwards app arguments given as --a=<arg>.
        public bool IsSquirrelLauncher =>
            Path.GetFileName(LauncherPath ?? "").Equals("Update.exe", StringComparison.OrdinalIgnoreCase);

        // The newest app-x.y.z folder; Discord runs from here and version.dll must live here.
        public string LatestAppDir
        {
            get
            {
                try
                {
                    return Directory
                        .GetDirectories(RootDir, "app-*")
                        .Select(d => new { d, v = ParseVersion(Path.GetFileName(d).Substring(4)) })
                        .OrderByDescending(x => x.v)
                        .Select(x => x.d)
                        .FirstOrDefault();
                }
                catch
                {
                    return null;
                }
            }
        }

        static Version ParseVersion(string s)
        {
            Version v;
            return Version.TryParse(s, out v) ? v : new Version(0, 0);
        }

        // The shortcut carries our proxy flag (any port); a user's own --proxy-server is not ours.
        public bool ShortcutProxied => DiscordClients.HasOurProxyArgument(ShortcutArgs);
    }

    public class DiscordClients
    {
        readonly Logger logger;
        readonly string dataDir;

        public DiscordClients(Logger logger, string dataDir)
        {
            this.logger = logger;
            this.dataDir = dataDir;
        }

        static readonly string[] Flavors = { "Discord", "DiscordPTB", "DiscordCanary", "DiscordDevelopment" };

        static string Display(string flavor)
        {
            switch (flavor)
            {
                case "DiscordPTB":
                    return "Discord PTB";
                case "DiscordCanary":
                    return "Discord Canary";
                case "DiscordDevelopment":
                    return "Discord Development";
                default:
                    return flavor;
            }
        }

        // Path segment after "Local" names the flavor, e.g. ...\AppData\Local\DiscordPTB\app-1.0.1.
        static string FlavorFromPath(string path)
        {
            if (string.IsNullOrEmpty(path))
                return null;
            foreach (string part in path.Split('\\').Reverse())
            {
                string hit = Flavors.FirstOrDefault(f => f.Equals(part, StringComparison.OrdinalIgnoreCase));
                if (hit != null)
                    return hit;
            }
            return null;
        }

        static string RootFromWorkingDir(string wd)
        {
            if (string.IsNullOrEmpty(wd))
                return null;
            string name = Path.GetFileName(wd.TrimEnd('\\'));
            return name.StartsWith("app-", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(wd.TrimEnd('\\')) : wd;
        }

        // Discord's newer root launcher (seen since 1.0.9261) sits next to Update.exe as <Flavor>.exe.
        static string PickLauncher(string root, string flavor)
        {
            string modern = Path.Combine(root, flavor + ".exe");
            if (File.Exists(modern))
                return modern;
            return Path.Combine(root, "Update.exe");
        }

        public List<DiscordClient> Scan(IEnumerable<string> customRoots)
        {
            var found = new List<DiscordClient>();

            // 1. Start menu shortcuts created by the Discord installer.
            string startMenu = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                @"Microsoft\Windows\Start Menu\Programs\Discord Inc"
            );
            if (Directory.Exists(startMenu))
            {
                foreach (string lnk in Directory.GetFiles(startMenu, "*.lnk"))
                {
                    try
                    {
                        var shell = new IWshRuntimeLibrary.WshShell();
                        var link = (IWshRuntimeLibrary.IWshShortcut)shell.CreateShortcut(lnk);
                        string flavor = FlavorFromPath(link.WorkingDirectory) ?? FlavorFromPath(link.TargetPath);
                        string root = RootFromWorkingDir(link.WorkingDirectory) ?? Path.GetDirectoryName(link.TargetPath);
                        if (flavor == null || root == null || found.Any(c => c.Key == flavor))
                            continue;
                        found.Add(
                            new DiscordClient
                            {
                                Key = flavor,
                                Flavor = flavor,
                                DisplayName = Display(flavor),
                                RootDir = root,
                                ShortcutPath = lnk,
                                ShortcutArgs = link.Arguments,
                                LauncherPath = File.Exists(link.TargetPath) ? link.TargetPath : PickLauncher(root, flavor)
                            }
                        );
                    }
                    catch (Exception ex)
                    {
                        logger.Log($"Could not read shortcut {lnk}: {ex.Message}", LogType.WARNING);
                    }
                }
            }

            // 2. Standard install folders without a shortcut.
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            foreach (string flavor in Flavors)
            {
                string root = Path.Combine(local, flavor);
                if (found.Any(c => c.Key == flavor) || !LooksLikeDiscord(root))
                    continue;
                found.Add(
                    new DiscordClient
                    {
                        Key = flavor,
                        Flavor = flavor,
                        DisplayName = Display(flavor),
                        RootDir = root,
                        LauncherPath = PickLauncher(root, flavor)
                    }
                );
            }

            // 3. Folders the user picked by hand.
            foreach (string root in customRoots ?? new string[0])
            {
                DiscordClient c = FromFolder(root);
                if (c != null && !found.Any(x => x.RootDir.Equals(c.RootDir, StringComparison.OrdinalIgnoreCase)))
                    found.Add(c);
            }
            return found;
        }

        public static bool LooksLikeDiscord(string root)
        {
            try
            {
                return Directory.Exists(root)
                    && (File.Exists(Path.Combine(root, "Update.exe")) || Directory.GetDirectories(root, "app-*").Length > 0);
            }
            catch
            {
                return false;
            }
        }

        // Builds a client from a folder the user chose; accepts the root or an app-* folder inside it.
        public static DiscordClient FromFolder(string folder)
        {
            if (string.IsNullOrEmpty(folder))
                return null;
            string root = RootFromWorkingDir(folder);
            if (!LooksLikeDiscord(root))
                return null;
            var probe = new DiscordClient { RootDir = root };
            string app = probe.LatestAppDir;
            string flavor = FlavorFromPath(root);
            if (flavor == null && app != null)
            {
                string exe = Directory
                    .GetFiles(app, "Discord*.exe")
                    .Select(Path.GetFileNameWithoutExtension)
                    .FirstOrDefault(n => Flavors.Contains(n, StringComparer.OrdinalIgnoreCase));
                flavor = exe ?? "Discord";
            }
            flavor = flavor ?? "Discord";
            return new DiscordClient
            {
                Key = "custom:" + root,
                Flavor = flavor,
                DisplayName = Display(flavor) + " (" + Path.GetFileName(root) + ")",
                RootDir = root,
                LauncherPath = PickLauncher(root, flavor)
            };
        }

        // ---------- proxy arguments ----------

        public static string ProxyArgument(DiscordClient c, string gostPort)
        {
            string flag = $"--proxy-server=http://127.0.0.1:{gostPort}";
            return c.IsSquirrelLauncher ? "--a=" + flag : flag;
        }

        public static string LaunchArguments(DiscordClient c, string gostPort)
        {
            return $"--processStart {c.ExeName} {ProxyArgument(c, gostPort)}";
        }

        // The one definition of "our proxy argument": what ProxyArgument writes, and what every
        // earlier version wrote (s0rp's 01A: "--a=--proxy-server=http://127.0.0.1:<GostPort>";
        // v2+: the same, or without "--a=" for Discord's newer launcher). localhost is accepted
        // as well. It must be one whole argument (optionally quoted), http only, any port, so a
        // user's own proxy (socks5://127.0.0.1:1080, a remote host, a list) is never ours.
        static readonly Regex OurProxyArg = new Regex(
            @"(?<=^|\s)""?(?:--a=)?--proxy-server=http://(?:127\.0\.0\.1|localhost):[0-9]{1,5}/?""?(?=\s|$)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static bool HasOurProxyArgument(string args)
        {
            return !string.IsNullOrEmpty(args) && OurProxyArg.IsMatch(args);
        }

        // ---------- running state ----------

        // True when the exe path belongs to this install (it lies under its root folder). Another
        // install of the same flavor (a second copy, a test folder) has the same process name
        // but must never be counted or closed as this one.
        static bool BelongsTo(DiscordClient c, string exePath)
        {
            if (string.IsNullOrEmpty(exePath) || string.IsNullOrEmpty(c.RootDir))
                return false;
            try
            {
                string root = Path.GetFullPath(c.RootDir).TrimEnd('\\') + "\\";
                return Path.GetFullPath(exePath).StartsWith(root, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        // Reads the main Discord process command line (the one without --type=) via WMI.
        // Only processes started from this install's folder count.
        public ClientState GetState(DiscordClient c, string gostPort)
        {
            try
            {
                using (var searcher = new ManagementObjectSearcher(
                    $"SELECT CommandLine, ExecutablePath FROM Win32_Process WHERE Name = '{c.ExeName}'"))
                {
                    bool any = false;
                    var re = new Regex(@"(^|\s)--proxy-server=http://127\.0\.0\.1:" + Regex.Escape(gostPort) + @"(\s|$)");
                    foreach (ManagementObject mo in searcher.Get())
                    {
                        string cmd = mo["CommandLine"] as string ?? "";
                        if (cmd.Contains("--type="))
                            continue;
                        if (!BelongsTo(c, mo["ExecutablePath"] as string))
                            continue;
                        any = true;
                        if (re.IsMatch(cmd))
                            return ClientState.RunningWithProxy;
                    }
                    return any ? ClientState.RunningDirect : ClientState.Stopped;
                }
            }
            catch
            {
                bool running = false;
                foreach (Process p in Process.GetProcessesByName(c.Flavor))
                {
                    try
                    {
                        running |= BelongsTo(c, ImagePath(p));
                    }
                    catch { }
                    finally
                    {
                        p.Dispose();
                    }
                }
                return running ? ClientState.RunningDirect : ClientState.Stopped;
            }
        }

        // Closes this install's Discord processes only (matched by exe path, not just by name).
        public void Kill(DiscordClient c)
        {
            foreach (Process p in Process.GetProcessesByName(c.Flavor))
            {
                try
                {
                    if (!BelongsTo(c, ImagePath(p)))
                        continue;
                    p.Kill();
                    p.WaitForExit(3000);
                }
                catch { }
                finally
                {
                    p.Dispose();
                }
            }
        }

        // ---------- version.dll ----------

        enum MachineType
        {
            I386 = 0x014c,
            x64 = 0x8664
        }

        static MachineType GetMachineType(string fileName)
        {
            byte[] data = new byte[4096];
            using (var s = new FileStream(fileName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                s.Read(data, 0, data.Length);
            int peHeader = BitConverter.ToInt32(data, 60);
            return (MachineType)BitConverter.ToUInt16(data, peHeader + 4);
        }

        string DllSourceFor(DiscordClient c, string appDir)
        {
            string arch = "x64";
            try
            {
                if (GetMachineType(Path.Combine(appDir, c.ExeName)) == MachineType.I386)
                    arch = "x86";
            }
            catch (Exception ex)
            {
                logger.Log("Could not read Discord's PE header, assuming x64: " + ex.Message, LogType.WARNING);
            }
            return Path.Combine(dataDir, arch, "version.dll");
        }

        static string Hash(string file)
        {
            using (var sha = SHA256.Create())
            using (var s = File.OpenRead(file))
                return BitConverter.ToString(sha.ComputeHash(s));
        }

        // Lowercase hex SHA-256, as in manifest.json and sha256sum. Readable while Discord has
        // the DLL loaded (the loader shares read access).
        static string HexHash(string file)
        {
            using (var sha = SHA256.Create())
            using (var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                return BitConverter.ToString(sha.ComputeHash(s)).Replace("-", "").ToLowerInvariant();
        }

        // version.dll builds earlier versions of this app put into Discord, from every blob ever
        // committed at dist/x64/version.dll and dist/x86/version.dll (git log --all). The
        // upstream builds carry no version resource (ProductName etc. are empty), so only the
        // hash identifies them. Our own dp-* builds also say ProductName "Discord Proxifier".
        static readonly HashSet<string> KnownDllHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            // aiqinxuancai/discord-proxy v0.0.13 (upstream; shipped by v2.0.2 - v3.1.0, commit 60cd293)
            "3b34158840883789a8e0ef5d001d9e9d51badd224f4c2d207ddcf278098aab97", // x64
            "1252c8d19586efc0aae9a78af0677db6578217c26447ad8de9b1fef1c8fd00d9", // x86
            // dp-1.0.0 (our own build, commit b349dc0)
            "9a35a9a46d2c85d217448b9a8b13c640c4500496d4a6855638c6d494a8fd4981", // x64
            "b106b8d4ed4201456afa4f6c61197a03763f48e44848eacf047939325a27641e", // x86
        };

        // True when this version.dll is one this app installs or installed: our own build (by its
        // version resource), the same file as Data\x64 or Data\x86, or a known earlier build.
        public bool IsOurDll(string file)
        {
            try
            {
                if (FileVersionInfo.GetVersionInfo(file).ProductName == "Discord Proxifier")
                    return true;
            }
            catch { }
            string h;
            try
            {
                h = HexHash(file);
            }
            catch
            {
                return false;
            }
            if (KnownDllHashes.Contains(h))
                return true;
            foreach (string arch in new[] { "x64", "x86" })
            {
                string mine = Path.Combine(dataDir, arch, "version.dll");
                try
                {
                    if (File.Exists(mine) && HexHash(mine) == h)
                        return true;
                }
                catch { }
            }
            return false;
        }

        // An app-* folder of a real Discord install: it holds one of Discord's exes.
        static bool IsDiscordAppFolder(string app)
        {
            return Flavors.Any(f => File.Exists(Path.Combine(app, f + ".exe")));
        }

        // Installs (by root folder) where "Remove from Discord" ran: PrepareNewAppFolder leaves
        // them alone until Launch or Repair installs the DLL again (EnsureDll). In memory only,
        // so after an app restart a leftover of ours in an older app-* folder counts again.
        readonly HashSet<string> removedRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static string RootKey(DiscordClient c)
        {
            try
            {
                return Path.GetFullPath(c.RootDir).TrimEnd('\\');
            }
            catch
            {
                return c.RootDir ?? "";
            }
        }

        bool IsRemoved(DiscordClient c)
        {
            lock (removedRoots)
                return removedRoots.Contains(RootKey(c));
        }

        void SetRemoved(DiscordClient c, bool removed)
        {
            lock (removedRoots)
            {
                if (removed)
                    removedRoots.Add(RootKey(c));
                else
                    removedRoots.Remove(RootKey(c));
            }
        }

        // Puts the right version.dll into the newest app folder. Discord is only closed when the
        // DLL there is missing or outdated and the file is locked by a running Discord.
        // Returns false when no DLL is available (DP-502).
        public bool EnsureDll(DiscordClient c, out bool killedDiscord)
        {
            killedDiscord = false;
            SetRemoved(c, false); // Launch / Repair: the install uses the DLL again
            string app = c.LatestAppDir;
            if (app == null)
                return false;
            string source = DllSourceFor(c, app);
            if (!File.Exists(source))
            {
                logger.Log($"version.dll not found at {source}", LogType.ERROR);
                return false;
            }
            string target = Path.Combine(app, "version.dll");
            try
            {
                if (File.Exists(target) && Hash(target) == Hash(source))
                    return true;
            }
            catch { }

            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    File.Copy(source, target, true);
                    logger.Log($"Installed version.dll into {app}");
                    return true;
                }
                catch (IOException) when (attempt == 0)
                {
                    // Locked by a running Discord from this folder.
                    logger.Log($"version.dll in use, closing {c.DisplayName} to update it", LogType.WARNING);
                    Kill(c);
                    killedDiscord = true;
                    Thread.Sleep(1500);
                }
                catch (Exception ex)
                {
                    logger.Log($"Could not copy version.dll: {ex.Message}", LogType.ERROR);
                    return false;
                }
            }
            return false;
        }

        // Called periodically: after a Discord self-update the new app folder has no DLL yet.
        // Copy it without touching the running Discord (the new folder isn't loaded yet).
        // Only for an install that uses it: its shortcut starts Discord through the proxy, or an
        // older app-* folder still holds our version.dll. After "Remove from Discord" neither is
        // normally true; and until Launch or Repair (EnsureDll) the install is skipped anyway,
        // so a leftover DLL that couldn't be deleted doesn't bring it back in this run.
        public void PrepareNewAppFolder(DiscordClient c)
        {
            if (IsRemoved(c))
                return;
            string app = c.LatestAppDir;
            if (app == null || File.Exists(Path.Combine(app, "version.dll")))
                return;
            bool installed;
            try
            {
                installed = c.ShortcutProxied || Directory.GetDirectories(c.RootDir, "app-*")
                    .Any(d => !d.Equals(app, StringComparison.OrdinalIgnoreCase) && File.Exists(Path.Combine(d, "version.dll"))
                        && IsDiscordAppFolder(d) && IsOurDll(Path.Combine(d, "version.dll")));
            }
            catch
            {
                installed = false;
            }
            if (!installed)
                return;
            string source = DllSourceFor(c, app);
            if (!File.Exists(source))
                return;
            try
            {
                File.Copy(source, Path.Combine(app, "version.dll"), false);
                logger.Log($"Discord updated; installed version.dll into {app}");
            }
            catch { }
        }

        // ---------- remove from Discord ----------

        // Deletes our version.dll from every app-* folder of each install (Discord ships none
        // there; older folders may still hold one from before a Discord update). Only folders
        // that hold a Discord exe are touched, and only a DLL that IsOurDll recognises is
        // deleted; anything else is reported in LeftAlone. A file of ours in use by that
        // install's own Discord is freed by closing only the processes running from the folders
        // that hold such a file, then deleted. Discord is not started again.
        public void RemoveDlls(IEnumerable<DiscordClient> clients, RemovalResult r)
        {
            foreach (DiscordClient c in clients)
            {
                SetRemoved(c, true); // PrepareNewAppFolder: hands off until Launch / Repair
                string[] apps;
                try
                {
                    apps = Directory.Exists(c.RootDir) ? Directory.GetDirectories(c.RootDir, "app-*") : new string[0];
                }
                catch (Exception ex)
                {
                    r.DllFailures.Add(new RemovalFailure { Client = c.DisplayName, Path = c.RootDir, Reason = RemovalFailReason.Other, Message = ex.Message });
                    continue;
                }
                var locked = new List<string>();
                foreach (string app in apps)
                {
                    string f = Path.Combine(app, "version.dll");
                    if (!File.Exists(f))
                        continue;
                    if (!IsDiscordAppFolder(app))
                    {
                        logger.Log($"Left alone (no Discord exe in the folder): {f}", LogType.WARNING);
                        r.LeftAlone.Add(new RemovalFailure { Client = c.DisplayName, Path = f, Reason = RemovalFailReason.NotDiscordFolder, Message = "no Discord exe in the folder" });
                        continue;
                    }
                    if (!IsOurDll(f))
                    {
                        logger.Log($"Left alone (not ours): {f}", LogType.WARNING);
                        r.LeftAlone.Add(new RemovalFailure { Client = c.DisplayName, Path = f, Reason = RemovalFailReason.NotOurs, Message = "not ours" });
                        continue;
                    }
                    Exception err = TryDelete(f);
                    if (err == null)
                    {
                        r.DllsRemoved.Add(f);
                        logger.Log($"Removed {f}");
                    }
                    else if (err is IOException || err is UnauthorizedAccessException)
                        locked.Add(f); // loaded by a running Discord
                    else
                        r.DllFailures.Add(new RemovalFailure { Client = c.DisplayName, Path = f, Reason = RemovalFailReason.Other, Message = err.Message });
                }
                if (locked.Count == 0)
                    continue;

                int closed = CloseProcessesIn(c, locked.Select(Path.GetDirectoryName));
                if (closed > 0)
                {
                    r.ClosedClients.Add(c.DisplayName);
                    logger.Log($"Closed {closed} {c.DisplayName} process(es) to remove version.dll", LogType.WARNING);
                }
                foreach (string f in locked)
                {
                    Exception err = null;
                    for (int attempt = 0; attempt < 6; attempt++)
                    {
                        Thread.Sleep(500); // the loader lets go of the file shortly after the process ends
                        err = TryDelete(f);
                        if (err == null)
                            break;
                    }
                    if (err == null)
                    {
                        r.DllsRemoved.Add(f);
                        logger.Log($"Removed {f}");
                    }
                    else
                    {
                        logger.Log($"Could not remove {f}: {err.Message}", LogType.ERROR);
                        r.DllFailures.Add(new RemovalFailure
                        {
                            Client = c.DisplayName,
                            Path = f,
                            Reason = err is IOException || err is UnauthorizedAccessException ? RemovalFailReason.InUse : RemovalFailReason.Other,
                            Message = err.Message
                        });
                    }
                }
            }
        }

        static Exception TryDelete(string file)
        {
            try
            {
                FileAttributes a = File.GetAttributes(file);
                if ((a & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(file, a & ~FileAttributes.ReadOnly);
                File.Delete(file);
                return File.Exists(file) ? new IOException("The file is still there") : null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        // Removes our proxy flag (OurProxyArg) and nothing else.
        public static string StripProxyArgument(string args)
        {
            if (string.IsNullOrEmpty(args))
                return args ?? "";
            if (!OurProxyArg.IsMatch(args))
                return args.Trim();
            string s = OurProxyArg.Replace(args, " ");
            return Regex.Replace(s, @"\s{2,}", " ").Trim();
        }

        // Puts shortcuts that carry our proxy flag back to their plain form (the flag is removed,
        // everything else stays). extraLinks: other .lnk files to check, e.g. the whole
        // Start menu "Discord Inc" folder.
        public void RestoreShortcuts(IEnumerable<DiscordClient> clients, IEnumerable<string> extraLinks, RemovalResult r)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var links = clients.Where(c => c.ShortcutPath != null).Select(c => Tuple.Create(c.ShortcutPath, c))
                .Concat((extraLinks ?? new string[0]).Select(p => Tuple.Create(p, (DiscordClient)null)));
            foreach (Tuple<string, DiscordClient> l in links)
            {
                string lnk = l.Item1;
                if (!seen.Add(lnk) || !File.Exists(lnk))
                    continue;
                try
                {
                    var shell = new IWshRuntimeLibrary.WshShell();
                    var link = (IWshRuntimeLibrary.IWshShortcut)shell.CreateShortcut(lnk);
                    string before = link.Arguments ?? "";
                    string after = StripProxyArgument(before);
                    if (after == before.Trim() || !OurProxyArg.IsMatch(before))
                        continue;
                    link.Arguments = after;
                    link.Save();
                    if (l.Item2 != null)
                        l.Item2.ShortcutArgs = after;
                    r.ShortcutsRestored.Add(lnk);
                    logger.Log($"Shortcut '{Path.GetFileName(lnk)}' restored: {after}");
                }
                catch (Exception ex)
                {
                    logger.Log($"Could not restore shortcut {lnk}: {ex.Message}", LogType.ERROR);
                    r.ShortcutFailures.Add(new RemovalFailure { Client = l.Item2?.DisplayName, Path = lnk, Reason = RemovalFailReason.Other, Message = ex.Message });
                }
            }
        }

        // The Start menu folder the Discord installer writes its shortcuts into.
        public static IEnumerable<string> StartMenuShortcuts()
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                @"Microsoft\Windows\Start Menu\Programs\Discord Inc"
            );
            try
            {
                return Directory.Exists(dir) ? Directory.GetFiles(dir, "*.lnk") : new string[0];
            }
            catch
            {
                return new string[0];
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int size);

        [DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr h);

        // Full path of a process's exe; works across 32/64-bit (Process.MainModule doesn't). null if unknown.
        static string ImagePath(Process p)
        {
            IntPtr h = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, p.Id);
            if (h == IntPtr.Zero)
                return null;
            try
            {
                var sb = new StringBuilder(1024);
                int size = sb.Capacity;
                return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString(0, size) : null;
            }
            finally
            {
                CloseHandle(h);
            }
        }

        // Closes the processes started from the given app-* folders of this install (those that
        // hold a locked version.dll of ours), and nothing else: other folders, another install
        // of the same flavor, or anything whose path can't be read, is left alone.
        public int CloseProcessesIn(DiscordClient c, IEnumerable<string> appDirs)
        {
            string root = Path.GetFullPath(c.RootDir).TrimEnd('\\') + "\\";
            List<string> dirs = (appDirs ?? new string[0])
                .Where(d => !string.IsNullOrEmpty(d))
                .Select(d => Path.GetFullPath(d).TrimEnd('\\') + "\\")
                .Where(d => d.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                    && d.Substring(root.Length).StartsWith("app-", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (dirs.Count == 0)
                return 0;
            int closed = 0;
            foreach (Process p in Process.GetProcesses())
            {
                try
                {
                    string exe = ImagePath(p);
                    if (exe == null || !dirs.Any(d => exe.StartsWith(d, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    logger.Log($"Closing {Path.GetFileName(exe)} (pid {p.Id}) of {c.DisplayName}", LogType.WARNING);
                    p.Kill();
                    p.WaitForExit(3000);
                    closed++;
                }
                catch { }
                finally
                {
                    p.Dispose();
                }
            }
            return closed;
        }

        // ---------- launch ----------

        // Starts Discord through the proxy. A Discord already running *without* the proxy is
        // restarted, because a second launch would only focus the existing window.
        public bool Launch(DiscordClient c, string gostPort, out bool restarted, out string error)
        {
            restarted = false;
            error = null;
            bool killed;
            if (!EnsureDll(c, out killed))
                logger.Log("Launching without a fresh version.dll; Discord's updater may not use the proxy", LogType.WARNING);
            restarted = killed;

            if (!killed && GetState(c, gostPort) == ClientState.RunningDirect)
            {
                logger.Log($"{c.DisplayName} is running without the proxy, restarting it", LogType.WARNING);
                Kill(c);
                restarted = true;
                Thread.Sleep(1000);
            }

            string args = LaunchArguments(c, gostPort);
            logger.Log($"Starting {c.DisplayName}: {Path.GetFileName(c.LauncherPath)} {args}");
            try
            {
                // ShellExecute: Discord must not inherit this app's handles. With CreateProcess
                // inheritance it kept a copy of the Direct route's listening socket, so the port
                // stayed bound after switching routes (DP-101).
                Process.Start(
                    new ProcessStartInfo(c.LauncherPath, args)
                    {
                        WorkingDirectory = c.LatestAppDir ?? c.RootDir,
                        UseShellExecute = true
                    }
                )?.Dispose();
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                logger.Log($"Error starting Discord: {ex.Message}", LogType.ERROR);
                return false;
            }
        }

        // ---------- Start menu shortcut ----------

        public void SetShortcutProxy(DiscordClient c, bool enable, string gostPort)
        {
            if (c.ShortcutPath == null)
                return;
            try
            {
                var shell = new IWshRuntimeLibrary.WshShell();
                var link = (IWshRuntimeLibrary.IWshShortcut)shell.CreateShortcut(c.ShortcutPath);
                link.Arguments = enable ? LaunchArguments(c, gostPort) : $"--processStart {c.ExeName}";
                link.Save();
                c.ShortcutArgs = link.Arguments;
                logger.Log($"Shortcut '{Path.GetFileName(c.ShortcutPath)}' arguments: {link.Arguments}");
            }
            catch (Exception ex)
            {
                logger.Log($"Error updating shortcut: {ex.Message}", LogType.ERROR);
            }
        }

        // Rewrites proxified shortcuts whose port or argument style is out of date
        // (e.g. "--a=" left over for Discord's newer launcher).
        public void FixProxifiedShortcuts(IEnumerable<DiscordClient> clients, string gostPort)
        {
            foreach (DiscordClient c in clients.Where(x => x.ShortcutProxied))
            {
                if ((c.ShortcutArgs ?? "").Trim() != LaunchArguments(c, gostPort))
                    SetShortcutProxy(c, true, gostPort);
            }
        }
    }
}
