using System;

namespace DiscordUnblocker
{
    public enum ErrorAction
    {
        Retry,
        SwitchMode,
        OpenSettings,
        AddBridges,
        ChangeEndpoint,
        KillLeftovers,
        OpenLogs,
        OpenFolder,
        BrowseDiscord,
        RescanDiscord,
        RetryDll,
        NewCircuit,
        InstallUpdate,
        ReleaseNotes,
        Repair,
        RetryHelper, // DP-603: look for a working route for Discord's updater again (Direct stays up)
        UseWarp      // switch the route to WARP by hand (asks for Cloudflare's terms if needed)
    }

    // A user-facing problem: a stable code (DP-xxx), an argument for the localized
    // description, and the one-click fixes the error card offers.
    public class AppError
    {
        public string Code;
        public string Arg;
        public ErrorAction[] Actions;

        // Info cards (e.g. an available update) use the accent colour and show the argument
        // instead of a DP code.
        public bool IsInfo;

        // Warning cards (amber): something works only partly; the connection itself is up.
        public bool IsWarning;

        // Text variant: the title and description come from "<Code><Variant>.t/.d" when set
        // (e.g. DP-201 with the user's own bridges), falling back to the code's own text.
        public string Variant;

        public string Title => string.Format(Text(".t"), Arg ?? "");
        public string DisplayCode => IsInfo ? (string.IsNullOrEmpty(Arg) ? "" : "v" + Arg) : Code;
        public string Description => string.Format(Text(".d"), Arg ?? "");

        string Text(string suffix)
        {
            if (!string.IsNullOrEmpty(Variant))
            {
                string v = L.T(Code + Variant + suffix);
                if (v != Code + Variant + suffix)
                    return v;
            }
            return L.T(Code + suffix);
        }

        public AppError(string code, string arg, params ErrorAction[] actions)
        {
            Code = code;
            Arg = arg;
            Actions = actions;
        }

        public static AppError For(string code, string arg = null, string variant = null)
        {
            AppError e = Make(code, arg, variant);
            e.Variant = variant;
            return e;
        }

        static AppError Make(string code, string arg, string variant)
        {
            switch (code)
            {
                case "DP-101":
                    return new AppError(code, arg, ErrorAction.KillLeftovers, ErrorAction.OpenSettings);
                case "DP-102":
                    return new AppError(code, arg, ErrorAction.Retry, ErrorAction.OpenLogs);
                case "DP-103":
                    return new AppError(code, arg, ErrorAction.OpenFolder, ErrorAction.Retry);
                case "DP-201":
                    // With the user's own bridges ("own"): they are what failed; the logs show why.
                    return variant == ".own"
                        ? new AppError(code, arg, ErrorAction.AddBridges, ErrorAction.SwitchMode, ErrorAction.OpenLogs)
                        : new AppError(code, arg, ErrorAction.AddBridges, ErrorAction.SwitchMode);
                case "DP-202":
                    return new AppError(code, arg, ErrorAction.Retry, ErrorAction.OpenLogs);
                case "DP-203":
                    return new AppError(code, arg, ErrorAction.SwitchMode, ErrorAction.AddBridges, ErrorAction.OpenLogs);
                case "DP-301":
                    return new AppError(code, arg, ErrorAction.SwitchMode, ErrorAction.Retry);
                case "DP-302":
                    return new AppError(code, arg, ErrorAction.Retry, ErrorAction.SwitchMode);
                case "DP-303":
                    return new AppError(code, arg, ErrorAction.ChangeEndpoint, ErrorAction.SwitchMode);
                case "DP-401":
                    return new AppError(code, arg, ErrorAction.Retry, ErrorAction.SwitchMode);
                case "DP-402":
                    return new AppError(code, arg, ErrorAction.NewCircuit, ErrorAction.SwitchMode);
                case "DP-700":
                    return new AppError(code, arg, ErrorAction.Retry, ErrorAction.AddBridges, ErrorAction.OpenLogs);
                case "DP-601":
                    return new AppError(code, arg, ErrorAction.SwitchMode, ErrorAction.Retry);
                case "DP-602":
                    return new AppError(code, arg, ErrorAction.SwitchMode, ErrorAction.Retry);
                case "DP-603":
                    // A warning: Direct works, only the route for Discord's updater (TLS 1.2) doesn't.
                    return new AppError(code, arg, ErrorAction.AddBridges, ErrorAction.UseWarp, ErrorAction.RetryHelper) { IsWarning = true };
                case "UPDATE":
                    return new AppError(code, arg, ErrorAction.InstallUpdate, ErrorAction.ReleaseNotes) { IsInfo = true };
                case "DP-501":
                    return new AppError(code, arg, ErrorAction.BrowseDiscord, ErrorAction.Repair);
                case "DP-502":
                    return new AppError(code, arg, ErrorAction.Repair, ErrorAction.OpenLogs);
                case "DP-503":
                    return new AppError(code, arg, ErrorAction.Repair, ErrorAction.OpenLogs);
                default:
                    return new AppError(code, arg, ErrorAction.Retry, ErrorAction.OpenLogs);
            }
        }
    }

    // Thrown inside the proxy engine to carry an error code up to the UI.
    public class ProxyFailure : Exception
    {
        public readonly string Code;
        public readonly string Arg;

        // Text variant for the card (AppError.Variant), e.g. ".own" when the user's own Tor
        // bridges were what failed.
        public string Variant { get; set; }

        public ProxyFailure(string code, string arg = null, string logMessage = null)
            : base(logMessage ?? code + (arg != null ? ": " + arg : ""))
        {
            Code = code;
            Arg = arg;
        }
    }
}
