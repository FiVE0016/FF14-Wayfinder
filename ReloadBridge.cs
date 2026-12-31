using System.Collections;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;

namespace LocalToolkit;

// Harmony remembers old replacements and resolves patch methods by module id + token.
// Only process-stable, type-neutral methods may appear in that history. The sole strong
// reference to a handler lives in the corresponding plugin load context.
internal static partial class ReloadBridge
{
    private sealed record Entry(MethodInfo Stub, FieldInfo Field, WeakReference Slot, Delegate Handler);
    private static readonly string Key = "Aether.Callbacks.v1." + typeof(ReloadBridge).Assembly.GetName().Name;
    private static readonly object Gate = string.Intern(Key);
    private static readonly Dictionary<MethodInfo, Entry> Active = new();
    private static readonly Dictionary<MethodInfo, MethodInfo> Methods = new();
    private static bool closed;

    private static ModuleBuilder Module()
    {
        var domain = AppDomain.CurrentDomain;
        if (domain.GetData(Key) is ModuleBuilder module) return module;
        using var scope = AssemblyLoadContext.Default.EnterContextualReflection();
        module = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName(Key), AssemblyBuilderAccess.Run)
            .DefineDynamicModule(Key);
        if (module.Assembly.IsCollectible) throw new InvalidOperationException("回调入口必须位于宿主上下文。");
        domain.SetData(Key, module);
        return module;
    }

    internal static MethodInfo Route(MethodInfo method) => Bind(method, null).Primary;

    internal static (MethodInfo Primary, MethodInfo? Finalizer) Bind(MethodInfo method, MethodInfo? finalizer)
    {
        lock (Gate)
        {
            ObjectDisposedException.ThrowIf(closed, typeof(ReloadBridge));
            if (Active.TryGetValue(method, out var existing) &&
                (finalizer == null || Active.ContainsKey(finalizer)))
                return (existing.Stub, finalizer == null ? null : Active[finalizer].Stub);

            // A scoped prefix and finalizer must have the same DeclaringType for __state.
            var module = Module();
            var signature = Signature(method) + (finalizer == null ? "" : "|" + Signature(finalizer));
            var name = "Callbacks.C" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(signature)));
            var type = module.GetType(name);
            if (type == null)
            {
                var builder = module.DefineType(name, TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
                Emit(module, builder, method, "Invoke");
                if (finalizer != null) Emit(module, builder, finalizer, "Finish");
                type = builder.CreateType()!;
            }
            var primary = Attach(type, method, "Invoke");
            return (primary, finalizer == null ? null : Attach(type, finalizer, "Finish"));
        }
    }

    private static string Signature(MethodInfo method) =>
        method.DeclaringType!.FullName + "." + method.Name + "<" +
        string.Join(",", method.GetGenericArguments().Select(t => t.AssemblyQualifiedName)) + ">(" +
        string.Join(",", method.GetParameters().Select(p => $"{p.Name}:{p.Attributes}:{p.ParameterType.AssemblyQualifiedName}")) +
        ")->" + method.ReturnType.AssemblyQualifiedName;

    // An external plugin's closed generic types must never become dependencies of
    // the permanent module. The short-lived adapter restores the precise input types.
    private static Type Neutral(Type type)
    {
        if (!type.IsCollectible && type.Assembly != typeof(ReloadBridge).Assembly) return type;
        if (type.IsValueType || type.IsByRef || type.IsPointer)
            throw new NotSupportedException($"回调签名含不可跨代传递的类型 {type}。");
        return typeof(object);
    }

    private static MethodInfo Attach(Type type, MethodInfo method, string name)
    {
        var stub = type.GetMethod(name)!;
        var field = type.GetField(name + "Slot")!;
        var args = stub.GetParameters().Select(p => p.ParameterType).ToArray();
        var actual = method.GetParameters();
        var handlerType = type.Assembly.GetType(type.FullName + name + "Handler", true)!;
        MethodInfo invoke = method;
        if (stub.ReturnType != method.ReturnType || !args.SequenceEqual(actual.Select(p => p.ParameterType)))
        {
            var adapter = new DynamicMethod(name, stub.ReturnType, args, typeof(ReloadBridge).Module, true);
            var il = adapter.GetILGenerator();
            for (var i = 0; i < args.Length; ++i)
            {
                il.Emit(OpCodes.Ldarg, i);
                if (args[i] != actual[i].ParameterType) il.Emit(OpCodes.Castclass, actual[i].ParameterType);
            }
            il.Emit(OpCodes.Call, method);
            il.Emit(OpCodes.Ret);
            invoke = adapter;
        }
        var handler = invoke.CreateDelegate(handlerType);
        var slot = new WeakReference(handler);
        // A reloaded external plugin can supply the same closed signature again.
        if (Methods.TryGetValue(stub, out var previous)) Active.Remove(previous);
        Methods[stub] = method;
        Active[method] = new(stub, field, slot, handler);
        field.SetValue(null, slot);
        return stub;
    }

    private static void Emit(ModuleBuilder module, TypeBuilder owner, MethodInfo method, string name)
    {
        var parameters = method.GetParameters();
        var args = parameters.Select(p => Neutral(p.ParameterType)).ToArray();
        var result = Neutral(method.ReturnType);
        var builder = module.DefineType(owner.FullName + name + "Handler",
            TypeAttributes.Public | TypeAttributes.Sealed, typeof(MulticastDelegate));
        builder.DefineConstructor(MethodAttributes.Public | MethodAttributes.RTSpecialName | MethodAttributes.HideBySig,
            CallingConventions.Standard, [typeof(object), typeof(nint)]).SetImplementationFlags(MethodImplAttributes.Runtime);
        builder.DefineMethod("Invoke", MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.NewSlot |
            MethodAttributes.HideBySig, result, args).SetImplementationFlags(MethodImplAttributes.Runtime);
        var handler = builder.CreateType()!;
        var field = owner.DefineField(name + "Slot", typeof(WeakReference), FieldAttributes.Static | FieldAttributes.Public);
        var stub = owner.DefineMethod(name, MethodAttributes.Public | MethodAttributes.Static, result, args);
        for (var i = 0; i < args.Length; ++i)
            stub.DefineParameter(i + 1, parameters[i].Attributes, parameters[i].Name);
        var il = stub.GetILGenerator();
        var missing = il.DefineLabel();
        il.Emit(OpCodes.Volatile);
        il.Emit(OpCodes.Ldsfld, field);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Brfalse, missing);
        il.Emit(OpCodes.Callvirt, typeof(WeakReference).GetProperty(nameof(WeakReference.Target))!.GetMethod!);
        il.Emit(OpCodes.Isinst, handler);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Brfalse, missing);
        for (var i = 0; i < args.Length; ++i) il.Emit(OpCodes.Ldarg, i);
        il.Emit(OpCodes.Callvirt, handler.GetMethod("Invoke")!);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(missing);
        il.Emit(OpCodes.Pop);
        for (var i = 0; i < args.Length; ++i)
            if (parameters[i].IsOut && args[i].IsByRef)
            {
                il.Emit(OpCodes.Ldarg, i);
                il.Emit(OpCodes.Initobj, args[i].GetElementType()!);
            }
        if (result != typeof(void))
        {
            if (args.Length > 0 && args[0] == result) il.Emit(OpCodes.Ldarg_0);
            else if (result == typeof(bool)) il.Emit(OpCodes.Ldc_I4_1);
            else
            {
                var local = il.DeclareLocal(result);
                il.Emit(OpCodes.Ldloca, local);
                il.Emit(OpCodes.Initobj, result);
                il.Emit(OpCodes.Ldloc, local);
            }
        }
        il.Emit(OpCodes.Ret);
    }

    // A transpiler factory is transient. Also redirect every injected call in its
    // output, since Harmony keeps the *resulting* DynamicMethod after Unpatch.
    internal static void RedirectCalls(ILGenerator il) =>
        il.Emit(OpCodes.Call, typeof(ReloadBridge).GetMethod(nameof(Redirect), BindingFlags.NonPublic | BindingFlags.Static)!);

    private static IEnumerable Redirect(IEnumerable instructions)
    {
        var list = (IList)instructions;
        var code = TargetHarmonyPatch.GetAssembly().GetType("HarmonyLib.CodeInstruction", true)!;
        var operand = code.GetField("operand")!;
        for (var i = 0; i < list.Count; ++i)
        {
            if (operand.GetValue(list[i]) is not MethodInfo call || call.Module.Assembly != typeof(ReloadBridge).Assembly)
                continue;
            var stub = Route(call);
            operand.SetValue(list[i], stub);
            if (stub.ReturnType != call.ReturnType)
                list.Insert(++i, Activator.CreateInstance(code, OpCodes.Castclass, call.ReturnType));
        }
        return instructions;
    }

    private static bool Owns(Entry entry) =>
        ReferenceEquals(entry.Field.GetValue(null), entry.Slot) && ReferenceEquals(entry.Slot.Target, entry.Handler);

    internal static bool Owns(MethodInfo method)
    {
        lock (Gate) return Active.TryGetValue(method, out var entry) && Owns(entry);
    }

    internal static bool HasModule => AppDomain.CurrentDomain.GetData(Key) is ModuleBuilder;

    internal static bool IsDetached(Guid moduleId, int token)
    {
        lock (Gate)
        {
            if (AppDomain.CurrentDomain.GetData(Key) is not ModuleBuilder module ||
                module.ModuleVersionId != moduleId || module.ResolveMethod(token) is not MethodInfo method ||
                method.DeclaringType?.GetField(method.Name + "Slot") is not { } field ||
                field.FieldType != typeof(WeakReference)) return false;
            return field.GetValue(null) is not WeakReference slot || slot.Target == null;
        }
    }

    // An older instance completing disposal late must not unpatch its successor.
    internal static void Unpatch(object harmony, MethodInfo remove, MethodBase target, MethodInfo method)
    {
        MethodInfo stub;
        lock (Gate)
        {
            if (Methods.TryGetValue(method, out var original)) method = original;
            if (!Active.TryGetValue(method, out var entry) || !Owns(entry)) return;
            stub = entry.Stub;
        }
        remove.Invoke(harmony, [target, stub]);
    }

    internal static string Describe()
    {
        lock (Gate)
        {
            var owned = 0;
            var lost = "";
            foreach (var (method, entry) in Active)
                if (Owns(entry)) ++owned;
                else if (lost.Length < 240) lost += $" {method.DeclaringType?.Name}.{method.Name}";
            return $"回调归属={owned}/{Active.Count} 错代={Active.Count - owned}{lost}";
        }
    }

    internal static void Detach()
    {
        lock (Gate)
        {
            closed = true;
            foreach (var entry in Active.Values)
                if (ReferenceEquals(entry.Field.GetValue(null), entry.Slot)) entry.Field.SetValue(null, null);
            Active.Clear();
            Methods.Clear();
        }
        PluginCompatibility.ClearCache();
        ClearPluginCaches();
    }

    static partial void ClearPluginCaches();
}
