using System;
using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

/// <summary>
/// Lightweight DOTNET_STARTUP_HOOKS shim loaded by CoreCLR before tModLoader.dll Main().
///
/// Universally resolves cross-version runtime & host mismatches when mods built against other
/// .NET target frameworks (.NET Framework 4.x, .NET 6/7/8/9/10/11, C# 13-14, or preview SDKs)
/// run on tModLoader's .NET 8 or .NET 10 runtime:
/// 1. Higher-major `System.Runtime` (e.g. v9/v10/v11 on .NET 8): loads `PocketHoster.Net10Runtime.dll`
///    (Version=11.0.0.0 TypeForwardedTo facade + C# 13/14 polyfills) into a private ALC with a
///    real on-disk Location for tModLoader's MetadataLoadContext.
/// 2. Any other BCL assembly (`System.*`, `Microsoft.CSharp`, `Microsoft.VisualBasic*`,
///    `Microsoft.Win32.*`, `netstandard`, `mscorlib`, `System.Private.CoreLib`) of any mismatched
///    version (4.x, 6, 7, 8, 9, 10, 11): redirects to the running runtime's Default ALC assembly.
/// 3. Host / tModLoader assemblies (`log4net`, `Newtonsoft.Json`, `ReLogic`, `FNA`, `MonoMod.*`,
///    etc.): redirects mismatched versions to the already-loaded host assembly in Default ALC.
/// 4. Automatically attaches a static Resolving handler to custom AssemblyLoadContexts (such as
///    tModLoader's collectible ModLoadContext) using ConditionalWeakTable so unloadable ALCs
///    remain fully GC-collectible.
/// </summary>
internal static class StartupHook
{
    private const string Net10RuntimeFileName = "PocketHoster.Net10Runtime.dll";

    [ThreadStatic]
    private static bool _resolving;

    private static int _initialized;
    private static readonly object FacadeLock = new();
    private static bool _facadeAttempted;
    private static Assembly _net10RuntimeFacade;
    private static Net10FacadeLoadContext _facadeAlc;
    private static readonly ConcurrentDictionary<string, byte> Announced = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConditionalWeakTable<AssemblyLoadContext, object> AttachedContexts = new();
    private static readonly object AttachedSentinel = new();

    private sealed class Net10FacadeLoadContext : AssemblyLoadContext
    {
        public Net10FacadeLoadContext() : base("PocketHoster.Net10Facade", isCollectible: false)
        {
        }

        protected override Assembly Load(AssemblyName assemblyName)
        {
            // Delegate every TypeForwardedTo target (System.Private.CoreLib, etc.) directly to
            // Default ALC so all runtime types keep 100% identity equality with the host runtime.
            return null;
        }
    }

    public static void Initialize()
    {
        if (System.Threading.Interlocked.Exchange(ref _initialized, 1) != 0)
            return;

        try
        {
            AssemblyLoadContext.Default.Resolving += OnDefaultResolving;
            AppDomain.CurrentDomain.AssemblyResolve += OnDomainAssemblyResolve;
            AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoad;

            foreach (AssemblyLoadContext existing in AssemblyLoadContext.All)
            {
                AttachToCustomContext(existing);
            }

            string facadePath = GetFacadePathIfPresent();
            Console.WriteLine(
                $"[PocketHoster.NetCompat] Active on .NET {Environment.Version} (Net10Facade={(facadePath != null ? "ready" : "missing")})");
        }
        catch
        {
            // StartupHook must never crash process startup.
        }
    }

    private static void OnAssemblyLoad(object sender, AssemblyLoadEventArgs args)
    {
        try
        {
            Assembly loaded = args?.LoadedAssembly;
            if (loaded == null || loaded.IsDynamic)
                return;
            AttachToCustomContext(AssemblyLoadContext.GetLoadContext(loaded));
        }
        catch
        {
        }
    }

    private static void AttachToCustomContext(AssemblyLoadContext alc)
    {
        if (alc == null || alc == AssemblyLoadContext.Default || ReferenceEquals(alc, _facadeAlc))
            return;
        if (AttachedContexts.TryGetValue(alc, out _))
            return;
        AttachedContexts.AddOrUpdate(alc, AttachedSentinel);
        // Static delegate does not capture `alc`, so collectible ALCs (ModLoadContext) can still unload.
        alc.Resolving += OnCustomAlcResolving;
    }

    private static Assembly OnDefaultResolving(AssemblyLoadContext alc, AssemblyName requested)
    {
        return TryResolveCompat(requested, isCustomContext: false);
    }

    private static Assembly OnCustomAlcResolving(AssemblyLoadContext alc, AssemblyName requested)
    {
        return TryResolveCompat(requested, isCustomContext: true);
    }

    private static Assembly OnDomainAssemblyResolve(object sender, ResolveEventArgs args)
    {
        if (string.IsNullOrEmpty(args?.Name))
            return null;
        try
        {
            return TryResolveCompat(new AssemblyName(args.Name), isCustomContext: false);
        }
        catch
        {
            return null;
        }
    }

    private static Assembly TryResolveCompat(AssemblyName requested, bool isCustomContext)
    {
        if (_resolving || requested == null || string.IsNullOrEmpty(requested.Name))
            return null;

        string simpleName = requested.Name;
        Version reqVer = requested.Version;

        // 1. Higher-major System.Runtime (e.g. .NET 9/10/11 mods on .NET 8): serve our v11.0.0.0
        //    facade FIRST so C# 13/14 types (ExtensionMarkerAttribute, Lock, etc.) resolve cleanly.
        if (reqVer != null &&
            reqVer.Major > Environment.Version.Major &&
            simpleName.Equals("System.Runtime", StringComparison.OrdinalIgnoreCase))
        {
            Assembly facade = GetOrLoadNet10Facade();
            if (facade != null)
            {
                AnnounceOnce(simpleName, reqVer, $"Net10Facade v{facade.GetName().Version}");
                return facade;
            }
        }

        // 2. Direct CoreLib match for any version.
        if (simpleName.Equals("System.Private.CoreLib", StringComparison.OrdinalIgnoreCase))
        {
            Assembly coreLib = typeof(object).Assembly;
            AnnounceOnce(simpleName, reqVer, $"v{coreLib.GetName().Version}");
            return coreLib;
        }

        bool isBcl = IsBclAssembly(simpleName);
        bool isKnownHost = IsKnownHostAssembly(simpleName);

        // In custom ALCs (e.g. tModLoader ModLoadContext), only intercept BCL & known host
        // assemblies so mod-to-mod dependency loading is never altered.
        if (isCustomContext && !isBcl && !isKnownHost)
            return null;

        // 3. Reuse already-loaded host / BCL assemblies in Default ALC when versions differ.
        if (reqVer != null)
        {
            Assembly loadedHost = FindLoadedDefaultAssembly(simpleName);
            if (loadedHost != null)
            {
                Version loadedVer = loadedHost.GetName().Version;
                if (loadedVer == null || loadedVer != reqVer)
                {
                    AnnounceOnce(simpleName, reqVer, loadedVer != null ? $"v{loadedVer}" : "loaded host");
                    return loadedHost;
                }
            }
        }

        // 4. Redirect any BCL assembly (4.x, 6, 7, 8, 9, 10, 11) or known host assembly by simple
        //    name through Default ALC so CoreCLR TPA binds the running runtime's implementation.
        if (!isBcl && !isKnownHost)
            return null;

        _resolving = true;
        try
        {
            Assembly resolved = AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName(simpleName));
            if (resolved != null)
            {
                Version resolvedVer = resolved.GetName().Version;
                AnnounceOnce(simpleName, reqVer, resolvedVer != null ? $"v{resolvedVer}" : $"runtime .NET {Environment.Version.Major}.{Environment.Version.Minor}");
            }
            return resolved;
        }
        catch
        {
            return null;
        }
        finally
        {
            _resolving = false;
        }
    }

    private static string GetFacadePathIfPresent()
    {
        try
        {
            string hookLoc = typeof(StartupHook).Assembly.Location;
            if (string.IsNullOrEmpty(hookLoc))
                return null;
            string dir = Path.GetDirectoryName(hookLoc);
            if (string.IsNullOrEmpty(dir))
                return null;
            string facadePath = Path.Combine(dir, Net10RuntimeFileName);
            return File.Exists(facadePath) ? facadePath : null;
        }
        catch
        {
            return null;
        }
    }

    private static Assembly GetOrLoadNet10Facade()
    {
        if (_facadeAttempted)
            return _net10RuntimeFacade;

        lock (FacadeLock)
        {
            if (_facadeAttempted)
                return _net10RuntimeFacade;
            _facadeAttempted = true;

            try
            {
                string facadePath = GetFacadePathIfPresent();
                if (facadePath == null)
                    return null;

                _facadeAlc = new Net10FacadeLoadContext();
                _net10RuntimeFacade = _facadeAlc.LoadFromAssemblyPath(facadePath);
            }
            catch
            {
                _net10RuntimeFacade = null;
            }
            return _net10RuntimeFacade;
        }
    }

    private static Assembly FindLoadedDefaultAssembly(string simpleName)
    {
        try
        {
            foreach (Assembly asm in AssemblyLoadContext.Default.Assemblies)
            {
                if (asm == null || asm.IsDynamic)
                    continue;
                string name = asm.GetName().Name;
                if (string.Equals(name, simpleName, StringComparison.OrdinalIgnoreCase))
                    return asm;
            }
        }
        catch
        {
        }
        return null;
    }

    private static void AnnounceOnce(string simpleName, Version reqVer, string targetLabel)
    {
        string key = $"{simpleName}:{reqVer}";
        if (Announced.TryAdd(key, 0))
        {
            string verPart = reqVer != null ? $" v{reqVer}" : "";
            Console.WriteLine($"[PocketHoster.NetCompat] Redirected {simpleName}{verPart} -> {targetLabel}");
        }
    }

    private static bool IsBclAssembly(string name)
    {
        return name.Equals("System.Runtime", StringComparison.OrdinalIgnoreCase)
            || name.Equals("System.Private.CoreLib", StringComparison.OrdinalIgnoreCase)
            || name.Equals("netstandard", StringComparison.OrdinalIgnoreCase)
            || name.Equals("mscorlib", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("System.", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Microsoft.CSharp", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Microsoft.VisualBasic", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Microsoft.VisualBasic.", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Microsoft.Win32.", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsKnownHostAssembly(string name)
    {
        return name.Equals("log4net", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Newtonsoft.Json", StringComparison.OrdinalIgnoreCase)
            || name.Equals("ReLogic", StringComparison.OrdinalIgnoreCase)
            || name.Equals("FNA", StringComparison.OrdinalIgnoreCase)
            || name.Equals("TerrariaHooks", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Ionic.Zip.Reduced", StringComparison.OrdinalIgnoreCase)
            || name.Equals("MP3Sharp", StringComparison.OrdinalIgnoreCase)
            || name.Equals("NVorbis", StringComparison.OrdinalIgnoreCase)
            || name.Equals("StbImageSharp", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Steamworks.NET", StringComparison.OrdinalIgnoreCase)
            || name.Equals("RailSDK.Net", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("MonoMod.", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Mono.Cecil", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Mono.Cecil.", StringComparison.OrdinalIgnoreCase);
    }
}
