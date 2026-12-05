namespace SonicRoute
{
    /// <summary>Keep packaged activation and commands separate from portable installs.</summary>
    internal sealed class AppRuntimeIdentity
    {
#if NET48
        internal static AppRuntimeIdentity Current { get; } = new AppRuntimeIdentity(false, true);
#else
        internal static AppRuntimeIdentity Current { get; } = new AppRuntimeIdentity(
            StoreInterop.NativePackageIdentity.IsPackaged(), false);
#endif

        internal bool IsPackaged { get; }
        internal string MutexName { get; }
        internal string ActivateSinkTitle { get; }
        internal string ActivateMessageName { get; }
        internal string CommandEdition { get; }

        internal AppRuntimeIdentity(bool packaged, bool legacy, string? edition = null)
        {
            if (packaged && legacy) throw new System.ArgumentException("Legacy is not a packaged edition.");
            edition ??= BuildIdentity.Edition;
            IsPackaged = packaged;
            string? instanceId = System.Environment.GetEnvironmentVariable("SONICROUTE_INSTANCE_ID");
            string instanceSuffix = string.IsNullOrWhiteSpace(instanceId) ? "" : "_" + instanceId.Trim();
            bool storeLite = packaged && edition == "Lite";
            string suffix = instanceSuffix + (storeLite ? "_StoreLite" : packaged ? "_Store" : legacy ? "_Legacy" : edition == "Full" ? "_Full" : "");
            MutexName = @"Local\SonicRoute" + suffix + "_9NQZGRTPM1NT";
            ActivateSinkTitle = "SonicRoute" + suffix + "_ActivateSink";
            ActivateMessageName = "SonicRoute" + suffix + "_ActivateMain";
            CommandEdition = (string.IsNullOrWhiteSpace(instanceId) ? "" : instanceId.Trim() + "_")
                + (storeLite ? "StoreLite" : packaged ? "Store" : legacy ? "Legacy" : edition);
        }
    }
}
