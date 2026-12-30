using System;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace PPGModEnabler
{
    /// <summary>
    /// The patch for game version 1.28.81 and later builds that work the same way. That version did more than stub the
    /// old mod loader: nothing calls it any more, the compiler is gone, and a new mod menu asks a list of IModLoader
    /// objects instead. The only one the game registers is a Lua loader that does nothing yet.
    ///
    /// So the mod loader itself lives in a separate file (PPGModEnabler.Runtime.dll, source in
    /// Runtime\CSharpModLoader.cs), and Assembly-CSharp.dll only gets calls to it:
    ///   1. ModLoadStep.Initialise            registers the C# loader next to the Lua one
    ///   2. CatalogBehaviour.Populate         starts the mods and adds their items to the toybox
    ///   3. CatalogBehaviour.Spawn            applies BeforeSpawn/AfterSpawn to a spawned item
    ///   4. ObjectState.CreateNew             the same for items in contraptions and pasted objects
    ///   5. CatalogBehaviour.PerformMod       put back, older mods call it
    ///   6. ApplyModification, InternalsVisibleTo   let the loader reach the game code it needs
    /// </summary>
    internal static partial class AssemblyPatcher
    {
        private sealed class HookPlan : IPlan
        {
            private readonly ModuleDefinition m;
            private readonly TypeDefinition catalog;
            private readonly MethodDefinition initialise, populate, spawn, createNew, applyModification;
            private readonly Instruction afterAddLoader, populateEnd, beforeSpawnEvent, afterInstantiate;
            private readonly VariableDefinition spawnedInstance, createdInstance, createdAsset;
            private readonly TypeDefinition asset;
            private readonly TypeReference gameObject;

            public HookPlan(ModuleDefinition module)
            {
                m = module;
                catalog = FindType(m, "CatalogBehaviour");
                asset = FindType(m, "SpawnableAsset");
                initialise = Method(FindType(m, "ModLoadStep"), "Initialise", 0);
                populate = Method(catalog, "Populate", 0);
                applyModification = Method(catalog, "ApplyModification", 3);
                createNew = Method(FindType(m, "ObjectState"), "CreateNew", 2);
                spawn = catalog.Methods.SingleOrDefault(x => x.Name == "Spawn" && x.Parameters.Count == 2 && Same(x.Parameters[0].ParameterType, asset));
                Expect(spawn != null && spawn.HasBody, "CatalogBehaviour.Spawn(SpawnableAsset, bool) exists");
                Expect(!catalog.Methods.Any(x => x.Name == "PerformMod"), "CatalogBehaviour.PerformMod is gone");
                Expect(!populate.IsStatic && !spawn.IsStatic && !applyModification.IsStatic, "the catalog methods are not static");

                // ModLoaderRegistry.AddLoader(new LuaModLoader());   <- the C# loader goes right after this
                Instruction addLoader = Only(initialise, i => IsCallTo(i, "ModLoaderRegistry", "AddLoader"), "ModLoadStep.Initialise registers one loader");
                Expect(addLoader.Next?.OpCode == OpCodes.Pop, "ModLoadStep.Initialise ignores the result of AddLoader");
                afterAddLoader = addLoader.Next;

                populateEnd = Only(populate, i => i.OpCode == OpCodes.Ret, "CatalogBehaviour.Populate ends in one place");

                // GameObject instance = PerformInstantiation(...);  ...  ModdingApi.Events.OnItemSpawned.Invoke(...)
                Instruction instantiate = Only(spawn, i => IsCallTo(i, "CatalogBehaviour", "PerformInstantiation"), "CatalogBehaviour.Spawn makes one object");
                spawnedInstance = StoredIn(spawn, instantiate.Next);
                beforeSpawnEvent = Only(spawn, i => IsCallTo(i, "ModdingApi", "get_Events"), "CatalogBehaviour.Spawn raises OnItemSpawned");
                Expect(!IsJumpTarget(spawn, beforeSpawnEvent), "OnItemSpawned is raised unconditionally");

                // SpawnableAsset asset = Main.GetSpawnable(name);  GameObject instance = Object.Instantiate(asset.Prefab, ...);
                Instruction getSpawnable = Only(createNew, i => IsCallTo(i, "CatalogBehaviour", "GetSpawnable"), "ObjectState.CreateNew looks up one item");
                createdAsset = StoredIn(createNew, getSpawnable.Next);
                Instruction make = Only(createNew, i => IsCallTo(i, "UnityEngine.Object", "Instantiate"), "ObjectState.CreateNew makes one object");
                createdInstance = StoredIn(createNew, make.Next);
                afterInstantiate = make.Next;

                Expect(spawnedInstance.VariableType.FullName == "UnityEngine.GameObject" && createdInstance.VariableType.FullName == "UnityEngine.GameObject",
                    "spawned items are GameObjects");
                Expect(Same(createdAsset.VariableType, asset), "ObjectState.CreateNew works with a SpawnableAsset");
                gameObject = spawnedInstance.VariableType;
            }

            public void Apply()
            {
                var runtime = new AssemblyNameReference(ModCompiler.RuntimeName, new Version(0, 0, 0, 0));
                m.AssemblyReferences.Add(runtime);
                var hooks = new TypeReference(ModCompiler.RuntimeName, "Hooks", m, runtime);
                MethodReference registerLoader = Hook(hooks, "RegisterLoader");
                MethodReference catalogPopulated = Hook(hooks, "CatalogPopulated", catalog);
                MethodReference performMod = Hook(hooks, "PerformMod", asset, gameObject);

                ILProcessor il = initialise.Body.GetILProcessor();
                il.InsertAfter(afterAddLoader, il.Create(OpCodes.Call, registerLoader));

                // The return stays the target of any jump to the end; only its meaning moves down.
                il = populate.Body.GetILProcessor();
                populateEnd.OpCode = OpCodes.Ldarg_0;
                Instruction call = il.Create(OpCodes.Call, catalogPopulated);
                il.InsertAfter(populateEnd, call);
                il.InsertAfter(call, il.Create(OpCodes.Ret));

                il = spawn.Body.GetILProcessor();
                il.InsertBefore(beforeSpawnEvent, il.Create(OpCodes.Ldarg_1));
                il.InsertBefore(beforeSpawnEvent, il.Create(OpCodes.Ldloc, spawnedInstance));
                il.InsertBefore(beforeSpawnEvent, il.Create(OpCodes.Call, performMod));

                il = createNew.Body.GetILProcessor();
                Instruction loadAsset = il.Create(OpCodes.Ldloc, createdAsset);
                Instruction loadInstance = il.Create(OpCodes.Ldloc, createdInstance);
                il.InsertAfter(afterInstantiate, loadAsset);
                il.InsertAfter(loadAsset, loadInstance);
                il.InsertAfter(loadInstance, il.Create(OpCodes.Call, performMod));

                AddPerformMod(performMod);
                applyModification.IsAssembly = true;

                var attribute = new CustomAttribute(m.ImportReference(
                    typeof(System.Runtime.CompilerServices.InternalsVisibleToAttribute).GetConstructor(new[] { typeof(string) })));
                attribute.ConstructorArguments.Add(new CustomAttributeArgument(m.TypeSystem.String, ModCompiler.RuntimeName));
                m.Assembly.CustomAttributes.Add(attribute);
            }

            // public static void PerformMod(SpawnableAsset asset, GameObject instance) => Hooks.PerformMod(asset, instance);
            private void AddPerformMod(MethodReference performMod)
            {
                var method = new MethodDefinition("PerformMod", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, m.TypeSystem.Void);
                method.Parameters.Add(new ParameterDefinition("asset", ParameterAttributes.None, asset));
                method.Parameters.Add(new ParameterDefinition("instance", ParameterAttributes.None, gameObject));
                ILProcessor il = method.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Call, performMod);
                il.Emit(OpCodes.Ret);
                catalog.Methods.Add(method);
            }

            private MethodReference Hook(TypeReference hooks, string name, params TypeReference[] parameters)
            {
                var method = new MethodReference(name, m.TypeSystem.Void, hooks) { HasThis = false };
                foreach (TypeReference type in parameters)
                    method.Parameters.Add(new ParameterDefinition(type));
                return method;
            }

            private static Instruction Only(MethodDefinition method, Func<Instruction, bool> match, string what)
            {
                Instruction[] hits = method.Body.Instructions.Where(match).ToArray();
                Expect(hits.Length == 1, what + " (found " + hits.Length + " matches, expected 1)");
                return hits[0];
            }

            private static bool IsJumpTarget(MethodDefinition method, Instruction target) =>
                method.Body.Instructions.Any(i => i.Operand == target || i.Operand is Instruction[] many && many.Contains(target))
                || method.Body.ExceptionHandlers.Any(h => h.TryStart == target || h.TryEnd == target || h.HandlerStart == target || h.HandlerEnd == target);

            private static VariableDefinition StoredIn(MethodDefinition method, Instruction store)
            {
                VariableDefinition found = null;
                switch (store?.OpCode.Code)
                {
                    case Code.Stloc_0: found = method.Body.Variables[0]; break;
                    case Code.Stloc_1: found = method.Body.Variables[1]; break;
                    case Code.Stloc_2: found = method.Body.Variables[2]; break;
                    case Code.Stloc_3: found = method.Body.Variables[3]; break;
                    case Code.Stloc:
                    case Code.Stloc_S: found = (VariableDefinition)store.Operand; break;
                }
                Expect(found != null, method.DeclaringType.Name + "." + method.Name + " keeps the result in a variable");
                return found;
            }
        }
    }
}
