using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

namespace DiscordUnblocker
{
    public enum InstallStep
    {
        Downloading,
        Checking,
        Installing,
        Starting,
        Done,
        Failed
    }

    // A failure with a message for the user (already localized).
    public class InstallFailure : Exception
    {
        public InstallFailure(string message) : base(message) { }
    }

    // Gets the official Discord installer through the connected route, for someone who can't reach
    // discord.com to install Discord in the first place. It is run only when Discord Inc. signed it.
    public class DiscordInstaller
    {
        readonly Downloader downloader;
        readonly Logger logger;
        readonly string folder;
        const string Signer = "Discord Inc.";

        public DiscordInstaller(Downloader downloader, Logger logger, string folder = null)
        {
            this.downloader = downloader;
            this.logger = logger;
            this.folder = folder ?? Path.Combine(Path.GetTempPath(), "DiscordProxifier");
        }

        public static string FlavorFor(string channel)
        {
            return channel == "ptb" ? "DiscordPTB" : channel == "canary" ? "DiscordCanary" : "Discord";
        }

        public static Uri InstallerUrl(string channel)
        {
            string arch = Environment.Is64BitOperatingSystem ? "x64" : "x86";
            return new Uri($"https://discord.com/api/downloads/distributions/app/installers/latest?channel={channel}&platform=win&arch={arch}");
        }

        // Downloads into <folder>\DiscordSetup-<channel>.exe, replacing an older copy, and returns
        // the path once the signature checks out. Throws InstallFailure or OperationCanceledException.
        public async Task<string> DownloadAsync(string channel, DownloadItem progress, CancellationToken ct)
        {
            string name = $"DiscordSetup-{channel}.exe";
            progress.Url = InstallerUrl(channel);
            await downloader.RunAsync(progress, folder, ct, name);
            if (progress.State == DownloadState.Canceled)
                throw new OperationCanceledException();
            if (progress.State != DownloadState.Done)
                throw new InstallFailure(progress.Error);
            string path = progress.FilePath;
            string signer;
            if (!IsSignedByDiscord(path, out signer))
            {
                logger.Log($"Discord installer refused: signature not valid or not Discord's (signer: {signer ?? "none"})", LogType.ERROR);
                try
                {
                    File.Delete(path);
                }
                catch { }
                throw new InstallFailure(L.T("dl.err.signature"));
            }
            logger.Log($"Discord installer ({channel}) downloaded and verified, signed by {signer}");
            return path;
        }

        // Authenticode: the file's signature is valid and trusted, and the signer is Discord Inc.
        public static bool IsSignedByDiscord(string path, out string signer)
        {
            signer = null;
            try
            {
                if (!Authenticode(path))
                    return false;
                var cert = new X509Certificate2(X509Certificate.CreateFromSignedFile(path));
                signer = cert.GetNameInfo(X509NameType.SimpleName, false);
                return signer == Signer;
            }
            catch
            {
                return false;
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        class WinTrustFileInfo
        {
            public uint cbStruct = (uint)Marshal.SizeOf(typeof(WinTrustFileInfo));
            public string pcwszFilePath;
            public IntPtr hFile = IntPtr.Zero;
            public IntPtr pgKnownSubject = IntPtr.Zero;
        }

        [StructLayout(LayoutKind.Sequential)]
        class WinTrustData
        {
            public uint cbStruct = (uint)Marshal.SizeOf(typeof(WinTrustData));
            public IntPtr pPolicyCallbackData = IntPtr.Zero;
            public IntPtr pSIPClientData = IntPtr.Zero;
            public uint dwUIChoice = 2; // WTD_UI_NONE
            public uint fdwRevocationChecks = 0; // WTD_REVOKE_NONE: the line may be blocked
            public uint dwUnionChoice = 1; // WTD_CHOICE_FILE
            public IntPtr pFile;
            public uint dwStateAction = 0;
            public IntPtr hWVTStateData = IntPtr.Zero;
            public IntPtr pwszURLReference = IntPtr.Zero;
            public uint dwProvFlags = 0x00000010 | 0x00001000; // REVOCATION_CHECK_NONE | CACHE_ONLY_URL_RETRIEVAL
            public uint dwUIContext = 0;
            public IntPtr pSignatureSettings = IntPtr.Zero;
        }

        [DllImport("wintrust.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        static extern int WinVerifyTrust(IntPtr hwnd, [MarshalAs(UnmanagedType.LPStruct)] Guid action, [In] WinTrustData data);

        static bool Authenticode(string path)
        {
            var file = new WinTrustFileInfo { pcwszFilePath = path };
            IntPtr pFile = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(WinTrustFileInfo)));
            try
            {
                Marshal.StructureToPtr(file, pFile, false);
                var data = new WinTrustData { pFile = pFile };
                var genericVerifyV2 = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
                return WinVerifyTrust(new IntPtr(-1), genericVerifyV2, data) == 0;
            }
            finally
            {
                Marshal.DestroyStructure(pFile, typeof(WinTrustFileInfo));
                Marshal.FreeHGlobal(pFile);
            }
        }
    }
}
