using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;

internal static class Program
{
    private sealed class ModLikeLoadContext : AssemblyLoadContext
    {
        public ModLikeLoadContext() : base("DummyModAlc", isCollectible: true) { }
        protected override Assembly Load(AssemblyName assemblyName) => null;
    }

    private static int Main(string[] args)
    {
        if (args.Length < 1 || !File.Exists(args[0]))
        {
            Console.Error.WriteLine("Usage: SelfTest <DummyNet10Mod.dll>");
            return 2;
        }

        // 1. Load DummyNet10Mod in a fresh custom ALC BEFORE priming Default ALC
        //    (mirrors tModLoader's real ModLoadContext loading order).
        var modAlc = new ModLikeLoadContext();
        Assembly modAsm = modAlc.LoadFromAssemblyPath(Path.GetFullPath(args[0]));
        Type sampleType = modAsm.GetType("DummyNet10Mod.SampleNet10Type", throwOnError: true);

        MethodInfo runCheck = sampleType.GetMethod("RunCheck", BindingFlags.Public | BindingFlags.Static)
            ?? throw new Exception("RunCheck method not found!");

        object[] methodAttrs = runCheck.GetCustomAttributes(inherit: false);
        if (!methodAttrs.Any(a => a.GetType().FullName == "System.Runtime.CompilerServices.OverloadResolutionPriorityAttribute"))
            throw new Exception("OverloadResolutionPriorityAttribute did not materialize via GetCustomAttributes!");

        if (runCheck.ReturnType != typeof(string))
            throw new Exception($"Type identity mismatch: expected {typeof(string).AssemblyQualifiedName}, got {runCheck.ReturnType.AssemblyQualifiedName}");

        object result = runCheck.Invoke(null, new object[] { new[] { 10, 20, 30 } });
        if (!Equals(result, "ok:3:ExtensionMarkerAttribute"))
            throw new Exception($"Unexpected RunCheck result: {result}");

        // 2. Verify exact SubworldLibrary v2.3.1 crash path: TypeNameParser / GetTypeCore resolving
        //    System.Collections, Version=10.0.0.0 and System.Runtime, Version=10.0.0.0.
        Type hashSet10 = Type.GetType(
            "System.Collections.Generic.HashSet`1, System.Collections, Version=10.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a",
            throwOnError: true);
        if (hashSet10 != typeof(HashSet<>))
            throw new Exception($"HashSet<> type identity mismatch: {hashSet10.AssemblyQualifiedName}");

        Type queueInt10 = Type.GetType(
            "System.Collections.Generic.Queue`1[[System.Int32, System.Runtime, Version=10.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a]], System.Collections, Version=10.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a",
            throwOnError: true);
        if (queueInt10 != typeof(Queue<int>))
            throw new Exception($"Queue<int> type identity mismatch: {queueInt10.AssemblyQualifiedName}");

        // 3. Verify System.Runtime v9/v10/v11 facade has an on-disk Location and expected types
        foreach (string ver in new[] { "9.0.0.0", "10.0.0.0", "11.0.0.0" })
        {
            Assembly resolvedRuntime = AssemblyLoadContext.Default.LoadFromAssemblyName(
                new AssemblyName($"System.Runtime, Version={ver}, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a"));
            if (resolvedRuntime == null || string.IsNullOrEmpty(resolvedRuntime.Location) || !File.Exists(resolvedRuntime.Location))
                throw new Exception($"Resolved System.Runtime v{ver} facade has no on-disk Location!");
            if (resolvedRuntime.GetType("System.Runtime.CompilerServices.ExtensionMarkerAttribute") == null)
                throw new Exception($"ExtensionMarkerAttribute missing from System.Runtime v{ver}!");
            if (resolvedRuntime.GetType("System.Runtime.CompilerServices.ParamCollectionAttribute") == null)
                throw new Exception($"ParamCollectionAttribute missing from System.Runtime v{ver}!");
            if (resolvedRuntime.GetType("System.Threading.Lock") == null)
                throw new Exception($"System.Threading.Lock missing from System.Runtime v{ver}!");
            if (resolvedRuntime.GetType("System.Span`1") == null)
                throw new Exception($"System.Span`1 missing from System.Runtime v{ver}!");
            if (resolvedRuntime.GetType("System.ReadOnlySpan`1") == null)
                throw new Exception($"System.ReadOnlySpan`1 missing from System.Runtime v{ver}!");
        }

        // 4. Verify other BCL assemblies across .NET 6/7/9/10/11 resolve cleanly
        foreach (string spec in new[]
        {
            "System.Collections, Version=6.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a",
            "System.Collections, Version=7.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a",
            "System.Collections, Version=9.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a",
            "System.Collections, Version=10.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a",
            "System.Collections, Version=11.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a",
            "System.Linq, Version=10.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a",
            "System.Memory, Version=10.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a",
            "System.Console, Version=10.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a",
        })
        {
            Assembly asm = AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName(spec));
            if (asm == null)
                throw new Exception($"Failed to resolve {spec}");
        }

        Console.WriteLine("[NetCompat SelfTest] PASSED! CustomALC=OK, System.Collections v10=OK, System.Runtime v9-v11=OK, MultiNet=OK");
        return 0;
    }
}
