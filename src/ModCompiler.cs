using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Mono.Cecil;

namespace PPGModEnabler
{
    /// <summary>
    /// Compiles C# to a DLL in memory. Nothing that is compiled here is ever run by this tool.
    /// The game used to ship its own compiler (ppgModCompiler); version 1.28.81 no longer has it.
    /// </summary>
    internal static class ModCompiler
    {
        public const string RuntimeName = "PPGModEnabler.Runtime";
        private const string RuntimeSource = "PPGModEnabler.CSharpModLoader.cs";

        // What a mod may be compiled against: the assemblies the game's own ModLoader lists (assemblyLocations),
        // plus the ones their public types depend on. System.Net.Http, Steamworks and similar are left out on purpose.
        private static readonly string[] ModReferences =
        {
            "mscorlib", "netstandard", "System", "System.Core", "Newtonsoft.Json", "Ceras", "Assembly-CSharp", "Assembly-CSharp-firstpass",
            "UnityEngine", "UnityEngine.CoreModule", "UnityEngine.ParticleSystemModule", "UnityEngine.AudioModule",
            "UnityEngine.InputLegacyModule", "UnityEngine.TextRenderingModule", "UnityEngine.UI", "UnityEngine.UIModule",
            "UnityEngine.VideoModule", "UnityEngine.Physics2DModule", "UnityEngine.PhysicsModule", "UnityEngine.SpriteMaskModule",
            "UnityEngine.AnimationModule", "UnityEngine.AssetBundleModule", "UnityEngine.ImageConversionModule",
            "UnityEngine.IMGUIModule", "Unity.TextMeshPro", "Unity.Postprocessing.Runtime",
        };

        // Game types that were renamed since most mods were written: old name, new name.
        private static readonly KeyValuePair<string, string>[] RenamedTypes =
        {
            new KeyValuePair<string, string>("Modification", "SpawnableModification"),
        };

        public sealed class Result
        {
            public byte[] Assembly;   // null when it did not compile
            public string Errors;
        }

        public static List<MetadataReference> ReferencesForMods(string managedDir) =>
            ModReferences.Select(name => Path.Combine(managedDir, name + ".dll")).Where(File.Exists)
                .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)).ToList();

        public static Result CompileMod(string assemblyName, IEnumerable<string> files, List<MetadataReference> references)
        {
            var sources = new List<KeyValuePair<string, SourceText>>();
            foreach (string file in files)
            {
                try
                {
                    using (FileStream stream = File.OpenRead(SafeCopy.Long(file)))
                        sources.Add(new KeyValuePair<string, SourceText>(Path.GetFileName(file), SourceText.From(stream)));
                }
                catch (Exception ex)
                {
                    return new Result { Errors = "Could not read " + Path.GetFileName(file) + ": " + ex.Message };
                }
            }
            return Compile(assemblyName, sources, references, oldNames: true);
        }

        /// <summary>
        /// Compiles the in-game loader against the already patched Assembly-CSharp.dll of this installation.
        /// Throws PatchException when the game's code is not what the loader needs.
        /// </summary>
        public static byte[] CompileRuntime(byte[] patchedGame, string managedDir)
        {
            SourceText source;
            using (Stream stream = typeof(ModCompiler).Assembly.GetManifestResourceStream(RuntimeSource))
                source = SourceText.From(stream);
            List<MetadataReference> references = Directory.GetFiles(managedDir, "*.dll")
                .Where(path => !Path.GetFileName(path).Equals("Assembly-CSharp.dll", StringComparison.OrdinalIgnoreCase)
                            && !Path.GetFileName(path).Equals(RuntimeName + ".dll", StringComparison.OrdinalIgnoreCase)
                            && IsManaged(path))
                .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)).ToList();
            references.Add(MetadataReference.CreateFromImage(patchedGame));

            Result result = Compile(RuntimeName, new[] { new KeyValuePair<string, SourceText>("CSharpModLoader.cs", source) }, references);
            if (result.Assembly == null)
                throw new PatchException("the mod loader does not fit this game version: " + result.Errors);
            return result.Assembly;
        }

        private static Result Compile(string assemblyName, IEnumerable<KeyValuePair<string, SourceText>> sources, List<MetadataReference> references, bool oldNames = false)
        {
            var parse = new CSharpParseOptions(LanguageVersion.Latest);
            var trees = sources.Select(s => CSharpSyntaxTree.ParseText(s.Value, parse, s.Key)).ToList();
            var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release,
                allowUnsafe: false, warningLevel: 0, deterministic: true, assemblyIdentityComparer: DesktopAssemblyIdentityComparer.Default);
            CSharpCompilation compilation = CSharpCompilation.Create(assemblyName, trees, references, options);
            if (oldNames)
                compilation = AddOldNames(compilation, parse);
            using (var output = new MemoryStream())
            {
                var emitted = compilation.Emit(output);
                if (emitted.Success)
                    return new Result { Assembly = output.ToArray() };
                List<string> errors = emitted.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)
                    .Select(Describe).Distinct().ToList();
                return new Result
                {
                    Errors = string.Join("; ", errors.Take(5)) + (errors.Count > 5 ? "; and " + (errors.Count - 5) + " more" : ""),
                };
            }
        }

        /// <summary>Lets a mod use the old name of a renamed game type, unless the game or the mod itself has a type with that name.</summary>
        private static CSharpCompilation AddOldNames(CSharpCompilation compilation, CSharpParseOptions parse)
        {
            string aliases = string.Concat(RenamedTypes
                .Where(r => compilation.GetTypeByMetadataName(r.Key) == null && compilation.GetTypeByMetadataName(r.Value) != null)
                .Select(r => "global using " + r.Key + " = global::" + r.Value + ";\n"));
            return aliases.Length == 0 ? compilation : compilation.AddSyntaxTrees(CSharpSyntaxTree.ParseText(aliases, parse, "old game names"));
        }

        private static string Describe(Diagnostic d)
        {
            FileLinePositionSpan at = d.Location.GetLineSpan();
            string where = string.IsNullOrEmpty(at.Path) ? "" : at.Path + " line " + (at.StartLinePosition.Line + 1) + ": ";
            return where + d.GetMessage(System.Globalization.CultureInfo.InvariantCulture) + " (" + d.Id + ")";
        }

        private static bool IsManaged(string path)
        {
            try
            {
                System.Reflection.AssemblyName.GetAssemblyName(path);
                return true;
            }
            catch (BadImageFormatException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Looks at what compiled mod code really refers to. Unlike the text scan, this cannot be fooled by aliases,
    /// odd formatting or comments. It replaces the check that was in the game's own compiler.
    /// </summary>
    internal static class CodeInspector
    {
        private static readonly string[] BlockedNamespaces =
            { "System.Net", "System.Reflection.Emit", "System.CodeDom", "Microsoft.Win32", "Steamworks", "UnityEngine.Networking",
              "UnityEngine.Windows", "WatsonTcp", "System.Management", "PPGModEnabler", "Mono" };

        private static readonly Dictionary<string, string> BlockedTypes = new Dictionary<string, string>
        {
            ["System.Diagnostics.Process"] = "can start or stop other programs",
            ["System.Diagnostics.ProcessStartInfo"] = "can start or stop other programs",
            ["System.AppDomain"] = "loads or generates hidden code while running",
            ["System.Runtime.InteropServices.Marshal"] = "calls Windows functions directly",
            ["System.IO.FileStream"] = "writes, moves or deletes files",
            ["System.IO.StreamWriter"] = "writes, moves or deletes files",
            ["System.IO.FileSystemWatcher"] = "writes, moves or deletes files",
            ["UnityEngine.WWW"] = "can use the internet",
            ["TrustCache"] = "tampers with the game's mod safety code",
            ["SteamWorkshopController"] = "talks to the Steam Workshop",
            ["WorkshopUploaderDialog"] = "talks to the Steam Workshop",
            ["CompilerClient"] = "tampers with the game's mod safety code",
        };

        private static readonly string[] FileTypes =
            { "System.IO.File", "System.IO.Directory", "System.IO.FileInfo", "System.IO.DirectoryInfo", "System.IO.FileSystemInfo" };

        private static readonly string[] HarmlessFileUse =
            { "Exists", "get_Exists", "ReadAllText", "ReadAllLines", "ReadAllBytes", "ReadLines", "OpenText", "GetFiles", "GetDirectories", "EnumerateFiles",
              "EnumerateDirectories", "GetParent", "GetCurrentDirectory", "get_Name", "get_FullName", "get_Extension", "get_Length",
              "get_Directory", "get_DirectoryName", "get_Parent", "GetLastWriteTime", "ToString", ".ctor" };

        private static readonly string[] EnvironmentUse =
            { "GetFolderPath", "GetEnvironmentVariable", "GetEnvironmentVariables", "ExpandEnvironmentVariables", "SetEnvironmentVariable",
              "get_UserName", "get_UserDomainName", "get_MachineName", "Exit", "FailFast", "GetCommandLineArgs" };

        public static SortedSet<string> Inspect(byte[] assembly)
        {
            var reasons = new SortedSet<string>();
            using (ModuleDefinition module = ModuleDefinition.ReadModule(new MemoryStream(assembly)))
            {
                foreach (TypeReference type in module.GetTypeReferences())
                {
                    string space = Outermost(type).Namespace;
                    if (BlockedNamespaces.Any(b => space == b || space.StartsWith(b + ".", StringComparison.Ordinal)))
                        reasons.Add("uses " + space);
                    if (BlockedTypes.TryGetValue(type.FullName, out string reason))
                        reasons.Add(reason);
                }
                foreach (MemberReference member in module.GetMemberReferences())
                    InspectMember(member, reasons);
                if (module.GetTypes().SelectMany(t => t.Methods).Any(m => m.IsPInvokeImpl))
                    reasons.Add("calls Windows functions directly");
            }
            return reasons;
        }

        private static void InspectMember(MemberReference member, SortedSet<string> reasons)
        {
            string type = member.DeclaringType?.FullName ?? "";
            string name = member.Name;
            if (FileTypes.Contains(type) && !HarmlessFileUse.Contains(name))
                reasons.Add("writes, moves or deletes files");
            if (type == "System.Environment" && EnvironmentUse.Contains(name))
                reasons.Add("looks at folders or settings outside the game");
            if (type == "UnityEngine.Application" && name == "OpenURL")
                reasons.Add("can open web links");

            bool runsHiddenCode =
                (type == "System.Type" && (name == "GetType" || name == "InvokeMember" || name.StartsWith("GetTypeFrom", StringComparison.Ordinal) && name != "GetTypeFromHandle"))
                || (type == "System.Reflection.Assembly" && name != "get_FullName" && name != "op_Equality" && name != "op_Inequality")
                || (type == "System.Reflection.MethodBase" || type == "System.Reflection.MethodInfo" || type == "System.Reflection.ConstructorInfo") && (name == "Invoke" || name == "CreateDelegate")
                || (type == "System.Reflection.PropertyInfo" && (name == "SetValue" || name == "GetValue"))
                || (type == "System.Delegate" && name == "CreateDelegate")
                || (type == "System.Activator" && name != "CreateInstance`1" && ((member as MethodReference)?.IsGenericInstance != true) && TakesNames(member as MethodReference));
            if (runsHiddenCode)
                reasons.Add("runs code it looks up by name (reflection), which can hide what it does");
        }

        private static bool TakesNames(MethodReference method) =>
            method != null && method.Parameters.Any(p => p.ParameterType.FullName == "System.String");

        private static TypeReference Outermost(TypeReference type)
        {
            while (type.DeclaringType != null)
                type = type.DeclaringType;
            return type;
        }
    }
}
