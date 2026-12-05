using System.Security.Cryptography;
using System.Text;
using Corsac.Lang.Elf;
using Corsac.Lang.Ir;
using Corsac.Lang.Lto;
using IrBlock = Corsac.Lang.Ir.Block;

namespace Corsac.Lang.Metadata;

/// <summary>
/// Pre-optimization structural identity for explicitly shareable definitions.
/// Local constants are identified by contents, not unit-local serial numbers.
/// Native integrity is certified separately after code generation.
/// </summary>
public static class DefinitionSemantics
{
    public static Dictionary<string, byte[]> Capture(Module module)
    {
        Dictionary<string, Function> functions = module.Functions.ToDictionary(value => value.Name, StringComparer.Ordinal);
        Dictionary<string, DataItem> data = module.Data.ToDictionary(value => value.Name, StringComparer.Ordinal);
        Dictionary<string, byte[]> result = new(StringComparer.Ordinal);
        foreach (string name in functions.Values.Where(value => value.Exported && value.Coalescible && value.Async is null).Select(value => value.Name)
            .Concat(data.Values.Where(value => value.Exported && value.Coalescible).Select(value => value.Name)))
        {
            using SHA256 hash = SHA256.Create();
            using CryptoStream stream = new(Stream.Null, hash, CryptoStreamMode.Write);
            // --trace-semantics SYMBOL, --trace-semantics-out FILE: why two
            // units certify one definition differently. The references are
            // printed as they are walked and the bytes that would be hashed
            // are written to the file, for comparing unit with unit; that
            // symbol's own certificate is not a real one while traced.
            bool tracing = Switches.TraceSemantics == name && Switches.TraceSemanticsOut is not null;
            MemoryStream copy = new();
            using BinaryWriter writer = tracing ? new(copy, Encoding.UTF8, leaveOpen: true) : new(stream, Encoding.UTF8, leaveOpen: true);
            Dictionary<string, int> active = new(StringComparer.Ordinal);
            int visits = 0;
            void Reference(string symbol)
            {
                bool local = data.TryGetValue(symbol, out DataItem? item) && !item.Exported
                    || functions.TryGetValue(symbol, out Function? function) && !function.Exported;
                if (tracing) Console.Error.WriteLine("semantics " + name + ": " + (local ? "local " : "named ") + symbol);
                writer.Write(local);
                if (local) Definition(symbol); else writer.Write(symbol);
            }
            void Register(VReg? register)
            {
                writer.Write(register is not null);
                if (register is not null) { writer.Write(register.Id); writer.Write((byte)register.Type); }
            }
            void Definition(string symbol)
            {
                if (active.TryGetValue(symbol, out int cycle)) { writer.Write((byte)0); writer.Write(cycle); return; }
                if (++visits > 65536 || active.Count >= 128) throw new InvalidDataException("Definition semantics exceed graph budget: " + name);
                active.Add(symbol, active.Count);
                if (data.TryGetValue(symbol, out DataItem? item))
                {
                    writer.Write((byte)1); writer.Write(item.Align); writer.Write(item.ReadOnly); writer.Write(item.HasHeader); writer.Write(item.Zero);
                    writer.Write(item.Metadata); writer.Write(item.Descriptor); writer.Write(item.SelfRelative);
                    writer.Write(item.Bytes.Length); writer.Write(item.Bytes);
                    writer.Write(item.Relocs.Count);
                    foreach (DataReloc relocation in item.Relocs.OrderBy(value => value.Offset))
                    { writer.Write(relocation.Offset); writer.Write(relocation.Addend); writer.Write((byte)relocation.Field); Reference(relocation.Symbol); }
                }
                else
                {
                    Function function = functions[symbol];
                    writer.Write((byte)2); writer.Write((byte)function.Returns);
                    writer.Write(function.Async is not null);
                    if (function.Async is { } state)
                    {
                        writer.Write((byte)state.Kind);
                        Register(state.StateMachine); writer.Write(state.StateOffset); writer.Write(state.FieldsStart);
                        Reference(state.SizeSymbol);
                    }
                    writer.Write(function.Params.Count);
                    foreach (VReg parameter in function.Params) Register(parameter);
                    writer.Write(function.Slots.Count);
                    foreach (FrameSlot slot in function.Slots) { writer.Write(slot.Id); writer.Write(slot.Bytes); writer.Write(slot.Align); }
                    Dictionary<IrBlock, int> blocks = function.Blocks.Select((block, ordinal) => (block, ordinal)).ToDictionary(value => value.block, value => value.ordinal);
                    writer.Write(function.Blocks.Count);
                    foreach (IrBlock block in function.Blocks)
                    {
                        writer.Write(block.IsLandingPad); writer.Write(block.Instrs.Count);
                        foreach (Instr instruction in block.Instrs)
                        {
                            writer.Write((int)instruction.Op); Register(instruction.Dest);
                            writer.Write(instruction.Size); writer.Write(instruction.Signed); writer.Write(instruction.Offset);
                            writer.Write(instruction.Callee is not null);
                            if (instruction.Callee is not null) Reference(instruction.Callee);
                            writer.Write(instruction.Operands.Count);
                            foreach (Operand operand in instruction.Operands)
                            {
                                writer.Write((byte)operand.Type);
                                switch (operand)
                                {
                                    case RegOperand reg: writer.Write((byte)1); Register(reg.Reg); break;
                                    case ImmOperand immediate: writer.Write((byte)2); writer.Write(immediate.Value); break;
                                    case SymOperand address: writer.Write((byte)3); Reference(address.Name); writer.Write(address.Offset); break;
                                    case SlotOperand slot: writer.Write((byte)4); writer.Write(slot.Slot.Id); break;
                                    default: throw new InvalidDataException("Unknown IR operand in semantic identity");
                                }
                            }
                            writer.Write(instruction.Targets.Count);
                            foreach (IrBlock target in instruction.Targets) writer.Write(blocks[target]);
                            writer.Write(instruction.Default is null ? -1 : blocks[instruction.Default]);
                        }
                    }
                }
                active.Remove(symbol);
            }
            writer.Write(0); writer.Write(Target.Current.Name); writer.Write(Target.Current.WordSize);
            Definition(name);
            writer.Flush();
            if (tracing) File.WriteAllBytes(Switches.TraceSemanticsOut!, copy.ToArray());
            stream.FlushFinalBlock(); result.Add(name, hash.Hash!);
        }
        return result;
    }

    public static void Attach(ObjectFile obj, IReadOnlyDictionary<string, byte[]> semantics)
    {
        HashSet<string> definitions = obj.Symbols.Where(symbol => symbol.IsDefined && symbol.Global).Select(symbol => symbol.Name).ToHashSet(StringComparer.Ordinal);
        Dictionary<string, byte[]> certified = semantics.Where(pair => definitions.Contains(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        // A THROW MOVED OUT OF ITS FUNCTION (ThrowOutline), made after the
        // capture above: named by the SHA-256 of its own body and of the
        // unit's own data and functions it names (ThrowOutline.Digest), so its
        // name is its proof, as a layout name is (LayoutNames) -- two units'
        // copies of one name are one body.
        foreach (string name in definitions)
            if (Corsac.Lang.Opt.ThrowOutline.IsStub(name) && !certified.ContainsKey(name))
                certified[name] = SHA256.HashData(Encoding.UTF8.GetBytes("moved throw " + name));
        CoalescingContract.Attach(obj, certified);
    }
}
