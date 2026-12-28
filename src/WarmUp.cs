using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core.Commands;
using CounterStrikeSharp.API.Modules.Memory;

namespace K4Duels;

// .NET compiles a method when it is called for the first time, and the game waits for it: the first use of a
// feature froze the server for 10-30 ms. This compiles the methods of the plugin, and what they call in
// CounterStrikeSharp, in the background while the plugin loads. It only reads code: no method is called.
internal sealed class WarmUp
{
    private static readonly Dictionary<short, OpCode> Codes = typeof(OpCodes).GetFields()
        .Select(f => (OpCode)f.GetValue(null)!).ToDictionary(c => c.Value);

    // Compiled code needs memory. An object of .NET (a list, a LINQ query ...) has many methods that nobody calls, so
    // its virtual methods wait here until a call is found. .NET itself calls the ones in this list, for example in foreach.
    private static readonly string[] CalledByNet = ["MoveNext", "Dispose", "get_Current", "GetEnumerator", "Equals", "GetHashCode", "Compare"];
    private List<(string Name, MethodInfo Method)> _waiting = [];
    private Dictionary<string, HashSet<Type>> _calls = CalledByNet.ToDictionary(n => n, _ => new HashSet<Type> { typeof(object) });
    private HashSet<Type> _created = [];

    private readonly Assembly _plugin = typeof(WarmUp).Assembly;
    private HashSet<nint> _seen = [];
    private Stack<MethodBase> _open = new();
    private volatile bool _stop;

    public void Start(Action? then = null)
    {
        // This class asks the game when it is used for the first time, so it must start here and not in the background.
        try { RuntimeHelpers.RunClassConstructor(typeof(VirtualFunctions).TypeHandle); }
        catch { }
        Task.Run(() => CompileAll(then));
    }

    private void CompileAll(Action? then)
    {
        try
        {
            foreach (var type in _plugin.GetTypes().Append(typeof(CommandManager))) // CommandManager: runs before every command
                foreach (var method in type.GetMethods(All).Concat<MethodBase>(type.GetConstructors(All))) Add(method);
            do
            {
                while (!_stop && _open.TryPop(out var method)) Compile(method);
                _waiting.RemoveAll(AddIfCalled);
            }
            while (!_stop && _open.Count > 0);
            (_seen, _open, _waiting, _calls, _created) = ([], new(), [], new(), []); // the lists need about 4 MB
            if (!_stop) then?.Invoke();
        }
        catch
        {
            // Not needed for anything: the rest is compiled at the first use.
        }
    }

    // At Unload: a thread that still works would keep the old plugin in memory.
    public void Stop() => _stop = true;

    private const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public |
                                     BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    private bool IsOwn(Type type) => type.Assembly == _plugin || type.Assembly == typeof(Server).Assembly;

    // .NET itself is delivered compiled, only its generic code (lists, dictionaries ...) is not ready for new types.
    private void Add(MethodBase? method)
    {
        if (method?.DeclaringType is not { } type || method.IsAbstract || method.ContainsGenericParameters || type.IsSubclassOf(typeof(Delegate))) return;
        if (!IsOwn(type) && !method.IsGenericMethod && !type.IsGenericType) return;
        if (type == typeof(Unsafe)) return; // is never called: .NET writes the code of these methods directly
        if (_seen.Add(method.MethodHandle.Value)) _open.Push(method);
    }

    // A new object: its own versions of virtual methods are called through a base class or an interface.
    private void AddVirtual(Type created)
    {
        if (!_created.Add(created) || created.IsByRefLike || created.IsSubclassOf(typeof(Delegate)) || (!IsOwn(created) && !created.IsGenericType)) return;
        foreach (var method in created.GetMethods(All).Where(m => m.IsVirtual))
        {
            if (IsOwn(created)) Add(method);
            // A name with a point belongs to one interface. Only the interface for foreach is important.
            else if (!method.Name.Contains('.') || method.Name.StartsWith("System.Collections.Generic.IEnumer"))
                _waiting.Add((method.Name[(method.Name.LastIndexOf('.') + 1)..], method));
        }
    }

    private bool AddIfCalled((string Name, MethodInfo Method) own)
    {
        if (!_calls.TryGetValue(own.Name, out var types)) return false;
        foreach (var type in types)
        {
            if (!type.IsAssignableFrom(own.Method.DeclaringType)) continue;
            Add(own.Method);
            return true;
        }
        return false;
    }

    private void Compile(MethodBase method)
    {
        Type[]? ofType = method.DeclaringType!.IsGenericType ? method.DeclaringType.GetGenericArguments() : null;
        Type[]? ofMethod = method.IsGenericMethod ? method.GetGenericArguments() : null;
        try
        {
            RuntimeHelpers.PrepareMethod(method.MethodHandle, ofType?.Select(t => t.TypeHandle).Concat(ofMethod?.Select(t => t.TypeHandle) ?? []).ToArray()
                                                              ?? ofMethod?.Select(t => t.TypeHandle).ToArray());
        }
        catch
        {
            return;
        }

        // Which methods does it call? Every instruction is a code of one or two bytes and its operand.
        byte[] il = method.GetMethodBody()?.GetILAsByteArray() ?? [];
        for (int i = 0; i < il.Length;)
        {
            short value = il[i++];
            if (value == 0xFE) value = (short)(0xFE00 | il[i++]);
            var kind = Codes[value].OperandType;
            if (kind is OperandType.InlineMethod or OperandType.InlineTok or OperandType.InlineField)
            {
                try
                {
                    var member = method.Module.ResolveMember(BitConverter.ToInt32(il, i), ofType, ofMethod);
                    // CounterStrikeSharp builds a small method per entity class to create its objects.
                    if (member is FieldInfo { DeclaringType: { Name: "FastNew`2", ContainsGenericParameters: false } fastNew })
                        RuntimeHelpers.RunClassConstructor(fastNew.TypeHandle);
                    Add(member as MethodBase ?? (member as FieldInfo)?.DeclaringType!.TypeInitializer);
                    if (member is ConstructorInfo { DeclaringType: { } created }) AddVirtual(created);
                    else if (member is MethodInfo { IsVirtual: true, DeclaringType: { } called })
                    {
                        if (!_calls.TryGetValue(member.Name, out var types)) _calls[member.Name] = types = [];
                        types.Add(called);
                    }
                }
                catch { }
            }
            i += kind switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, i),
                _ => 4,
            };
        }
    }
}
