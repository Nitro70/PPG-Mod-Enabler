using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;

namespace PPGModEnabler
{
    internal enum BuildStatus
    {
        Ok,
        Blocked,   // looks risky and the user has not approved exactly these files
        Error,     // does not compile, or its files could not be read
    }

    internal sealed class BuiltMod
    {
        public string Folder;
        public string Name;
        public BuildStatus Status;
        public string Dll = "";
        public string Key = "";          // changes when the mod, the game or this tool changes
        public string ContentKey = "";   // changes only when the mod's code changes; what an approval is tied to
        public string Message = "";
        public readonly SortedSet<string> Reasons = new SortedSet<string>();
        public bool Approved;
    }

    /// <summary>
    /// Checks and compiles every mod in the Mods folder. The game starts the tool for this (--build-mods), and the
    /// tool does it itself after patching. A mod that looks risky is not handed to the game until the user approves it.
    /// </summary>
    internal static class ModBuild
    {
        /// <summary>The tool's own folder inside the game folder: a copy of the tool, compiled mods and approvals.</summary>
        public static string HomeDir(GameInfo game) => Path.Combine(game.GameDir, "PPGModEnabler");
        public static string ToolPath(GameInfo game) => Path.Combine(HomeDir(game), "PPG-Mod-Enabler.exe");
        public static string CompiledDir(GameInfo game) => Path.Combine(HomeDir(game), "compiled");
        private static string ApprovedPath(GameInfo game) => Path.Combine(HomeDir(game), "approved-mods.txt");

        /// <summary>Started by the game. Prints one line per mod for the in-game loader and nothing else.</summary>
        public static int RunForGame(GameInfo game)
        {
            foreach (BuiltMod mod in BuildAll(game, null))
                Console.WriteLine(string.Join("|", "PPGME1", Encode(mod.Folder), mod.Status.ToString().ToLowerInvariant(), Encode(mod.Dll), mod.Key, Encode(mod.Message)));
            return 0;
        }

        public static List<BuiltMod> BuildAll(GameInfo game, Action<string> progress)
        {
            var built = new List<BuiltMod>();
            if (!Directory.Exists(game.ModsDir))
                return built;
            Directory.CreateDirectory(CompiledDir(game));

            HashSet<string> approved = ReadApproved(game);
            string gameKey = SafeCopy.HashHex(File.ReadAllBytes(game.AssemblyPath)) + SafeCopy.HashHex(File.ReadAllBytes(typeof(ModBuild).Assembly.Location));
            List<MetadataReference> references = null;

            // The same folders the game looks at: directly inside Mods, with a mod.json.
            foreach (string folder in Directory.GetDirectories(game.ModsDir).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                string meta = Path.Combine(folder, ModScanner.MetaFile);
                if (!File.Exists(meta))
                    continue;
                var mod = new BuiltMod { Folder = folder, Name = Path.GetFileName(folder) };
                built.Add(mod);
                try
                {
                    ModReport report = ModScanner.ScanMod(folder, meta, "Mods");
                    mod.Name = report.Name;
                    progress?.Invoke(mod.Name);
                    if (report.Risk == Risk.Suspicious)
                        mod.Reasons.UnionWith(report.Reasons);
                    Build(game, mod, File.ReadAllText(meta), gameKey, ref references);
                    mod.Approved = approved.Contains(mod.ContentKey);
                    if (mod.Status == BuildStatus.Ok && mod.Reasons.Count > 0 && !mod.Approved)
                    {
                        mod.Status = BuildStatus.Blocked;
                        mod.Dll = "";
                        mod.Message = "This mod " + string.Join("; it ", mod.Reasons) + ". If you trust it, close the game, run PPG Mod Enabler and pick 4.";
                    }
                }
                catch (Exception ex)
                {
                    mod.Status = BuildStatus.Error;
                    mod.Dll = "";
                    mod.Message = ex.Message;
                }
            }
            RemoveUnused(game, built);
            return built;
        }

        /// <summary>Removes this tool's compiled copies of mods that changed or are gone.</summary>
        private static void RemoveUnused(GameInfo game, List<BuiltMod> built)
        {
            var used = new HashSet<string>(built.Select(b => b.Key));
            foreach (string file in Directory.GetFiles(CompiledDir(game)))
            {
                string name = Path.GetFileName(file);
                if (!Regex.IsMatch(name, @"^[0-9a-f]{64}\.dll(\.sha256)?$") || used.Contains(name.Substring(0, 64)))
                    continue;
                try
                {
                    File.Delete(file);
                }
                catch (IOException)
                {
                    // Only a leftover; the next run tries again.
                }
            }
        }

        private static void Build(GameInfo game, BuiltMod mod, string json, string gameKey, ref List<MetadataReference> references)
        {
            List<string> scripts = ModScanner.ListedScripts(json).Select(s => Path.GetFullPath(Path.Combine(mod.Folder, s))).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (scripts.Count == 0)
                throw new InvalidDataException("mod.json lists no scripts");
            string missing = scripts.FirstOrDefault(s => !File.Exists(SafeCopy.Long(s)));
            if (missing != null)
                throw new FileNotFoundException("mod.json lists a script that does not exist: " + Path.GetFileName(missing));

            mod.ContentKey = ContentKey(mod.Folder, scripts);
            mod.Key = SafeCopy.HashHex(Encoding.UTF8.GetBytes(mod.ContentKey + gameKey));
            string dll = Path.Combine(CompiledDir(game), mod.Key + ".dll");

            byte[] assembly = ReadCached(dll);
            if (assembly == null)
            {
                references = references ?? ModCompiler.ReferencesForMods(game.ManagedDir);
                // A unique name, so two mods (or two versions of one) never get mixed up inside the game.
                string name = Regex.Replace(mod.Name, "[^A-Za-z0-9]+", "_").Trim('_') + "_" + mod.Key.Substring(0, 12);
                ModCompiler.Result result = ModCompiler.CompileMod(name, scripts, references);
                if (result.Assembly == null)
                {
                    mod.Status = BuildStatus.Error;
                    mod.Message = "Does not compile with this game version. " + result.Errors;
                    return;
                }
                assembly = result.Assembly;
                WriteCached(dll, assembly);
            }
            mod.Reasons.UnionWith(CodeInspector.Inspect(assembly));
            mod.Status = BuildStatus.Ok;
            mod.Dll = dll;
        }

        // The hash next to a compiled mod catches half-written files, for example after a crash.
        private static byte[] ReadCached(string dll)
        {
            if (!File.Exists(dll) || !File.Exists(dll + ".sha256"))
                return null;
            byte[] bytes = File.ReadAllBytes(dll);
            return SafeCopy.HashHex(bytes) == File.ReadAllText(dll + ".sha256").Trim() ? bytes : null;
        }

        private static void WriteCached(string dll, byte[] bytes)
        {
            File.WriteAllBytes(dll, bytes);
            File.WriteAllText(dll + ".sha256", SafeCopy.HashHex(bytes));
        }

        /// <summary>A hash of all code in the mod: listed scripts, every .cs file, and any program or .dll it ships.</summary>
        private static string ContentKey(string folder, List<string> scripts)
        {
            var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (string script in scripts)
                files["script " + (SafeCopy.IsInside(script, folder) ? SafeCopy.Relative(folder, script) : script).ToLowerInvariant()] = script;
            SafeCopy.Walk(folder, file =>
            {
                string ext = Path.GetExtension(file).ToLowerInvariant();
                if (ext == ".cs" || ext == ".dll" || ModScanner.ProgramExtensions.Contains(ext))
                    files["file " + SafeCopy.Relative(folder, SafeCopy.Short(file)).ToLowerInvariant()] = file;
            }, link => files["link " + link] = null, (dir, ex) => throw new IOException("part of the mod could not be read: " + dir, ex));

            var text = new StringBuilder();
            using (SHA256 sha = SHA256.Create())
            {
                foreach (KeyValuePair<string, string> file in files)
                {
                    text.Append(file.Key).Append(' ');
                    if (file.Value != null)
                        using (FileStream stream = File.OpenRead(SafeCopy.Long(file.Value)))
                            text.Append(BitConverter.ToString(sha.ComputeHash(stream)));
                    text.Append('\n');
                }
            }
            return SafeCopy.HashHex(Encoding.UTF8.GetBytes(text.ToString()));
        }

        private static HashSet<string> ReadApproved(GameInfo game)
        {
            string path = ApprovedPath(game);
            return new HashSet<string>(File.Exists(path) ? File.ReadAllLines(path).Select(l => l.Split('\t')[0]) : new string[0]);
        }

        /// <summary>Remembers that the user trusts exactly these files. Any change to the mod's code needs a new approval.</summary>
        public static void Approve(GameInfo game, BuiltMod mod)
        {
            File.AppendAllText(ApprovedPath(game), mod.ContentKey + "\t" + mod.Name.Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ') + Environment.NewLine);
            mod.Approved = true;
        }

        private static string Encode(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text ?? ""));
    }
}
