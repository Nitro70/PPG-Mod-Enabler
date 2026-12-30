// This file is not compiled into the tool. The tool carries it as text and compiles it on the user's PC against
// their own copy of the game (see ModCompiler.CompileRuntime). If a game update changed something this code needs,
// it does not compile and the tool refuses to patch, instead of breaking the game.
//
// It runs inside the game (Unity's Mono). It never compiles mods itself: it asks the tool to check and build them.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;

namespace PPGModEnabler.Runtime
{
    /// <summary>The four entry points the patched Assembly-CSharp.dll calls.</summary>
    public static class Hooks
    {
        private static CSharpModLoader loader;

        /// <summary>From ModLoadStep.Initialise, right after the game registers its own (inactive) Lua loader.</summary>
        public static void RegisterLoader()
        {
            if (loader != null)
                return;
            loader = new CSharpModLoader();
            ModLoaderRegistry.AddLoader(loader);
            Debug.Log(CSharpModLoader.LogPrefix + "C# mod loader registered");
        }

        /// <summary>From the end of CatalogBehaviour.Populate: the vanilla items are known, the buttons are not made yet.</summary>
        public static void CatalogPopulated(CatalogBehaviour catalog)
        {
            Guard("starting mods", () => loader?.StartMods(catalog));
        }

        /// <summary>From CatalogBehaviour.Spawn, ObjectState.CreateNew (contraptions) and CatalogBehaviour.PerformMod (mods).</summary>
        public static void PerformMod(SpawnableAsset asset, GameObject instance)
        {
            if (asset && instance)
                Guard("spawning " + asset.name, () => loader?.PerformMod(asset, instance));
        }

        private static void Guard(string what, Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Debug.LogError(CSharpModLoader.LogPrefix + what + " failed: " + ex);
            }
        }
    }

    /// <summary>What the game's new mod menu and contraption code want to know about a mod.</summary>
    internal sealed class CSharpModInfo : IModInfo
    {
        private readonly ModMetaData meta;
        public CSharpModInfo(ModMetaData meta) { this.meta = meta; }

        public string Name => meta.Name ?? "Unnamed mod";
        public string Identifier => string.IsNullOrWhiteSpace(meta.UGCIdentity) ? meta.GetUniqueName() : meta.UGCIdentity;
        public string[] Authors => new[] { string.IsNullOrWhiteSpace(meta.Author) ? "unknown" : meta.Author };
        public string Summary => meta.Description ?? "";
        public string Version => meta.ModVersion ?? "";
        public string GameVersion => meta.GameVersion ?? "";
        public string[] Tags => meta.Tags ?? new string[0];
        public string[] Dependencies => new string[0];
        public string[] LoadBefore => new string[0];
        public string[] LoadAfter => new string[0];
    }

    internal sealed class LoadedMod
    {
        public string Folder;
        public ModMetaData Meta;
        public Mod Entry;
        public Assembly Assembly;     // null when the mod is blocked or did not compile
        public string BuildKey;       // which build of the mod is loaded
        public string Problem;        // shown in the mod menu instead of the description
        public bool Blocked;
        public bool Announced;        // added to the game's own mod lists
        public bool OnLoadCalled;

        public bool Runs => Assembly != null && Meta.Active;
    }

    internal sealed class BuildResult
    {
        public string Status, Dll, Key, Message;
    }

    internal sealed class CSharpModLoader : IModLoader, INamed
    {
        public const string LogPrefix = "[PPG Mod Enabler] ";
        private const string MetaFile = "mod.json";
        private const int BuildTimeoutMs = 5 * 60 * 1000;

        // The game loads mods on a worker thread and shows them on the main thread.
        private readonly object gate = new object();
        private readonly object buildGate = new object(); // separate, so a long build never blocks the main thread
        private readonly List<LoadedMod> mods = new List<LoadedMod>();
        private Dictionary<string, BuildResult> results;   // from the last build
        private Dictionary<string, string> stamps;         // file dates the last build was made from

        public string Name => "C# (PPG Mod Enabler)";

        // ---- what the game asks a mod loader ----

        public IEnumerable<Mod> GetMods()
        {
            lock (gate)
                return mods.Where(m => File.Exists(Path.Combine(m.Folder, MetaFile))).Select(m => m.Entry).ToArray();
        }

        public bool HasModWithId(string id) => TryGetModById(id, out _);

        public bool TryGetModById(string id, out Mod mod)
        {
            mod = GetMods().FirstOrDefault(m => m.Info.Identifier == id);
            return mod != null;
        }

        public Sprite GetThumbnail(Mod mod)
        {
            LoadedMod found = Find(mod);
            return found == null || string.IsNullOrEmpty(found.Meta.ThumbnailPath) ? null : ModLoader.GetThumbnail(found.Meta);
        }

        public bool IsEnabled(Mod mod) => Find(mod)?.Runs == true;

        public void Enable(Mod mod) => SetActive(Find(mod), true);

        public void Disable(Mod mod) => SetActive(Find(mod), false);

        public void Unload(Mod mod) => Disable(mod);

        public void OnUpdate() => Announce();

        public void OnCreateModEntryUi(Mod mod, ModEntryUiBehaviour ui)
        {
            LoadedMod found = Find(mod);
            if (found?.Problem == null)
                return;
            if (found.Assembly == null)
            {
                ui.StatusText.text = found.Blocked ? "BLOCKED" : "ERROR";
                ui.StatusText.color = found.Blocked ? Color.yellow : Color.red;
            }
            ui.DescriptionText.text = Utils.EscapeRichText(Shorten(found.Problem, 400));
        }

        /// <summary>Runs on a worker thread, once per mod folder, and again whenever a mod.json changes.</summary>
        public Task<bool> TryLoadAsync(IModSource source, DirectoryInfo dir)
        {
            // Workshop folders are left out on purpose: the game switched Workshop mods off, and so does this tool.
            if (!(source is ModFolderSource folderSource))
                return Task.FromResult(false);
            string metaPath = Path.Combine(dir.FullName, MetaFile);
            if (!File.Exists(metaPath))
                return Task.FromResult(false);

            BuildResult built = BuildFor(folderSource.Folder.FullName, dir.FullName);
            LoadedMod mod;
            lock (gate)
                mod = mods.FirstOrDefault(m => SamePath(m.Folder, dir.FullName));

            if (mod == null || mod.Assembly == null)
            {
                ModMetaData meta = ReadMeta(metaPath);
                if (meta == null)
                    return Task.FromResult(false);
                var fresh = new LoadedMod { Folder = dir.FullName, Meta = meta };
                fresh.Entry = new Mod(new CSharpModInfo(meta), this, source, new FileInfo(metaPath));
                Fill(fresh, built);
                lock (gate)
                {
                    if (mod != null)
                        mods.Remove(mod);
                    mods.Add(fresh);
                }
            }
            else if (built.Status != "ok" || built.Key != mod.BuildKey)
            {
                // Code that is already loaded cannot be swapped while the game runs.
                mod.Problem = "This mod's files changed. Restart the game to use the new version."
                    + (built.Status == "ok" ? "" : " The new version has a problem: " + built.Message);
            }
            return Task.FromResult(true);
        }

        private static void Fill(LoadedMod mod, BuildResult built)
        {
            if (built.Status == "ok")
            {
                try
                {
                    mod.Assembly = Assembly.Load(File.ReadAllBytes(built.Dll));
                    mod.BuildKey = built.Key;
                    Debug.Log(LogPrefix + "loaded " + mod.Meta.Name);
                    return;
                }
                catch (Exception ex)
                {
                    built = new BuildResult { Status = "error", Message = "The compiled mod could not be loaded: " + ex.Message };
                }
            }
            mod.Blocked = built.Status == "blocked";
            mod.Problem = built.Message;
            mod.Meta.HasErrors = true;
            mod.Meta.Errors = built.Message;
            mod.Entry.Errors = new[] { built.Message };
            Debug.LogWarning(LogPrefix + mod.Meta.Name + (mod.Blocked ? " is blocked: " : " did not load: ") + built.Message);
        }

        private static ModMetaData ReadMeta(string metaPath)
        {
            try
            {
                var meta = JsonConvert.DeserializeObject<ModMetaData>(File.ReadAllText(metaPath));
                if (meta == null)
                    return null;
                meta.MetaPath = metaPath;
                meta.MetaLocation = Path.GetDirectoryName(metaPath);
                meta.Author = meta.Author ?? "";
                meta.Name = meta.Name ?? Path.GetFileName(meta.MetaLocation);
                return meta;
            }
            catch (Exception ex)
            {
                Debug.LogError(LogPrefix + "could not read " + metaPath + ": " + ex.Message);
                return null;
            }
        }

        private LoadedMod Find(Mod mod)
        {
            lock (gate)
                return mods.FirstOrDefault(m => m.Entry == mod);
        }

        // ---- switching mods on and off in the mod menu ----

        private void SetActive(LoadedMod mod, bool active)
        {
            if (mod == null || mod.Assembly == null || mod.Meta.Active == active)
                return;
            mod.Meta.Active = active;
            try
            {
                // Change only this one value, so everything else in the file stays as its author wrote it.
                JObject json = JObject.Parse(File.ReadAllText(mod.Meta.MetaPath));
                string name = json.Property("Active", StringComparison.OrdinalIgnoreCase)?.Name ?? "Active";
                json[name] = active;
                File.WriteAllText(mod.Meta.MetaPath, json.ToString(Formatting.Indented));
            }
            catch (Exception ex)
            {
                Debug.LogError(LogPrefix + "could not save " + mod.Meta.MetaPath + ": " + ex.Message);
            }

            if (active)
            {
                CallOnLoad(mod);
            }
            else if (mod.OnLoadCalled)
            {
                mod.OnLoadCalled = false;
                Invoke(mod, "OnUnload");
            }
        }

        public void Reload(Mod mod)
        {
            // Nothing to do: changed files are noticed by date, and loaded code needs a game restart.
        }

        public void OnLoadMap(Map map)
        {
            // Too early: the item catalog does not exist yet. StartMods runs from the catalog instead.
        }

        public void Dispose()
        {
        }

        // ---- running mods (main thread only) ----

        /// <summary>Puts newly loaded mods in the game's own lists and calls their OnLoad once.</summary>
        private void Announce()
        {
            LoadedMod[] fresh;
            lock (gate)
            {
                fresh = mods.Where(m => !m.Announced).ToArray();
                foreach (LoadedMod mod in fresh)
                    mod.Announced = true;
            }
            foreach (LoadedMod mod in fresh)
            {
                if (mod.Assembly == null)
                    continue;
                ModLoader.LoadedMods.Add(mod.Meta);
                ModLoader.ModScripts[mod.Meta] = new ModScript { RelativePath = mod.Meta.MetaPath, LoadedAssembly = mod.Assembly };
                if (mod.Meta.Active)
                    CallOnLoad(mod);
            }
        }

        private static void CallOnLoad(LoadedMod mod)
        {
            if (mod.OnLoadCalled)
                return;
            mod.OnLoadCalled = true;
            Invoke(mod, "OnLoad");
        }

        /// <summary>Calls Main in every mod that is on, then adds what they registered. Runs once per map load.</summary>
        public void StartMods(CatalogBehaviour catalog)
        {
            Announce();
            ModAPI.ClearEvents();
            ModificationManager.BackgroundScripts.Clear();
            ModificationManager.Modifications.Clear();

            LoadedMod[] running;
            lock (gate)
                running = mods.Where(m => m.Runs).ToArray();
            foreach (LoadedMod mod in running)
                Invoke(mod, "Main");

            Dictionary<ModMetaData, Mod> entries = running.ToDictionary(m => m.Meta, m => m.Entry);
            foreach (KeyValuePair<SpawnableModification, ModMetaData> item in ModificationManager.Modifications.ToArray())
            {
                SpawnableModification change = item.Key;
                string label = item.Value.Name + ": item \"" + change.NameOverride + "\"";
                try
                {
                    if (!change.OriginalItem)
                    {
                        Debug.LogError(LogPrefix + label + " is based on an item this game version does not have");
                        continue;
                    }
                    if (string.IsNullOrEmpty(change.NameOverride) || catalog.GetSpawnable(change.NameOverride))
                    {
                        Debug.LogError(LogPrefix + label + " was left out, its name is empty or already taken");
                        continue;
                    }
                    catalog.ApplyModification(change, entries[item.Value].Info, change.OriginalItem);
                    if (change.InstantiateOverride != null)
                        catalog.GetSpawnable(change.NameOverride).InstantiateOverride = change.InstantiateOverride;
                }
                catch (Exception ex)
                {
                    Debug.LogError(LogPrefix + label + " could not be added: " + ex);
                }
            }

            if (ModificationManager.BackgroundScripts.Count > 0)
            {
                var holder = new GameObject("PPG Mod Enabler background scripts");
                foreach (Type script in ModificationManager.BackgroundScripts.ToArray())
                {
                    try
                    {
                        holder.AddComponent(script);
                    }
                    catch (Exception ex)
                    {
                        Debug.LogError(LogPrefix + "background script " + script.FullName + " failed: " + ex);
                    }
                }
            }
            Debug.Log(LogPrefix + running.Length + " mod(s) started, " + ModificationManager.Modifications.Count + " item(s) registered");
        }

        private static void Invoke(LoadedMod mod, string methodName)
        {
            try
            {
                Type type = mod.Assembly.GetType(mod.Meta.EntryPoint ?? "");
                if (type == null)
                {
                    Debug.LogWarning(LogPrefix + "could not find the entry class '" + mod.Meta.EntryPoint + "' in mod " + mod.Meta.Name);
                    return;
                }
                MethodInfo method = type.GetMethod(methodName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                    null, Type.EmptyTypes, null);
                if (method != null)
                    InModContext(mod.Meta, () => method.Invoke(null, null));
            }
            catch (Exception ex)
            {
                Debug.LogError(LogPrefix + mod.Meta.Name + " failed in " + methodName + ": " + ((ex as TargetInvocationException)?.InnerException ?? ex));
            }
        }

        /// <summary>ModAPI only works while the game knows which mod is calling. Contexts can nest.</summary>
        private static void InModContext(ModMetaData meta, Action action)
        {
            bool outerValid = ModAPI.metaDataIsValid;
            ModMetaData outer = outerValid ? ModAPI.Metadata : null;
            ModAPI.Metadata = meta;
            ModAPI.metaDataIsValid = true;
            try
            {
                action();
            }
            finally
            {
                ModAPI.Metadata = outer;
                ModAPI.metaDataIsValid = outerValid;
            }
        }

        /// <summary>Turns a freshly made vanilla object into the modded item: BeforeSpawn, then AfterSpawn.</summary>
        public void PerformMod(SpawnableAsset asset, GameObject instance)
        {
            CatalogBehaviour catalog = CatalogBehaviour.Main;
            if (!catalog || !catalog.spawnableByMod.TryGetValue(asset, out IModInfo info))
                return;
            LoadedMod mod;
            lock (gate)
                mod = mods.FirstOrDefault(m => m.Entry.Info == info);
            if (mod == null)
                return;
            catalog.beforeSpawnByAsset.TryGetValue(asset, out Action<GameObject> before);
            catalog.afterSpawnByAsset.TryGetValue(asset, out Action<GameObject> after);

            bool outerRemove = CatalogBehaviour.ShouldRemoveToRemoveWhenModded;
            CatalogBehaviour.ShouldRemoveToRemoveWhenModded = true;  // ModAPI.KeepExtraObjects sets it to false
            try
            {
                InModContext(mod.Meta, () =>
                {
                    before?.Invoke(instance);
                    after?.Invoke(instance);
                });
            }
            catch (Exception ex)
            {
                Debug.LogError(LogPrefix + mod.Meta.Name + " failed while spawning " + asset.name + ": " + ex);
            }
            finally
            {
                if (CatalogBehaviour.ShouldRemoveToRemoveWhenModded && instance)
                    foreach (RemoveWhenModded extra in instance.GetComponentsInChildren<RemoveWhenModded>(true))
                        Object.Destroy(extra.gameObject);
                CatalogBehaviour.ShouldRemoveToRemoveWhenModded = outerRemove;
            }
        }

        // ---- asking the tool to check and compile mods (worker thread) ----

        private BuildResult BuildFor(string modsRoot, string folder)
        {
            lock (buildGate)
            {
                string stamp = Stamp(folder);
                if (results == null || !stamps.TryGetValue(folder, out string known) || known != stamp)
                {
                    stamps = Directory.GetDirectories(modsRoot).ToDictionary(d => d, Stamp, StringComparer.OrdinalIgnoreCase);
                    stamps[folder] = stamp;
                    results = RunBuild();
                }
                return results.TryGetValue(folder, out BuildResult result)
                    ? result
                    : new BuildResult { Status = "error", Message = results.TryGetValue("", out BuildResult failure) ? failure.Message : "The mod compiler did not report on this mod." };
            }
        }

        private static string Stamp(string folder)
        {
            try
            {
                var text = new StringBuilder();
                foreach (FileInfo file in new DirectoryInfo(folder).GetFiles("*", SearchOption.AllDirectories))
                    if (file.Name == MetaFile || file.Extension.Equals(".cs", StringComparison.OrdinalIgnoreCase))
                        text.Append(file.FullName).Append('|').Append(file.Length).Append('|').Append(file.LastWriteTimeUtc.Ticks).Append('\n');
                return text.ToString();
            }
            catch (Exception)
            {
                return "";
            }
        }

        private static Dictionary<string, BuildResult> RunBuild()
        {
            var found = new Dictionary<string, BuildResult>(StringComparer.OrdinalIgnoreCase);
            string gameDir = Path.GetFullPath(".");
            string tool = Path.Combine(gameDir, "PPGModEnabler", "PPG-Mod-Enabler.exe");
            try
            {
                if (!File.Exists(tool))
                    throw new FileNotFoundException("the mod compiler is missing. Run PPG Mod Enabler again and pick 1");
                using (var process = new Process())
                {
                    process.StartInfo = new ProcessStartInfo(tool, "--build-mods --game \"" + gameDir.TrimEnd('\\', '/') + "\"")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        WorkingDirectory = Path.GetDirectoryName(tool),
                    };
                    var output = new StringBuilder();
                    process.OutputDataReceived += (sender, line) => { if (line.Data != null) lock (output) output.Append(line.Data).Append('\n'); };
                    process.Start();
                    process.BeginOutputReadLine();
                    if (!process.WaitForExit(BuildTimeoutMs))
                    {
                        process.Kill();
                        throw new TimeoutException("compiling the mods took too long");
                    }
                    process.WaitForExit(); // also waits for the last lines of output

                    string[] lines;
                    lock (output)
                        lines = output.ToString().Split('\n');
                    foreach (string line in lines)
                    {
                        // PPGME1|folder|status|dll|key|message, text fields in base64
                        string[] part = line.Trim().Split('|');
                        if (part.Length == 6 && part[0] == "PPGME1")
                            found[Decode(part[1])] = new BuildResult { Status = part[2], Dll = Decode(part[3]), Key = part[4], Message = Decode(part[5]) };
                    }
                    if (found.Count == 0 && process.ExitCode != 0)
                        throw new InvalidOperationException("the mod compiler stopped with code " + process.ExitCode);
                }
            }
            catch (Exception ex)
            {
                Debug.LogError(LogPrefix + "could not build mods: " + ex);
                found[""] = new BuildResult { Status = "error", Message = "Could not build mods: " + ex.Message };
            }
            return found;
        }

        private static string Decode(string base64) => Encoding.UTF8.GetString(Convert.FromBase64String(base64));

        private static string Shorten(string text, int length) => text.Length <= length ? text : text.Substring(0, length) + "...";

        private static bool SamePath(string a, string b) =>
            string.Equals(a.TrimEnd('\\', '/'), b.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
    }
}
