#nullable enable
using Corsac.Lang.Ir;

namespace Corsac.Lang.Opt;

using Block = Corsac.Lang.Ir.Block;

/// <summary>
/// A load from read-only data at a known address is the data.
///
/// A string literal's count sits in its header, and `s.Length` on one is a
/// load the compiler laid down itself: the value is in the module, in the
/// bytes it is about to write to the file. So it is read here and the load
/// becomes an immediate. The same holds for any read-only item -- a
/// descriptor's instance size, a jump table -- as long as the word being
/// read is not a relocation, whose value the linker decides.
///
/// The address must be a symbol, directly or through a single-definition
/// copy, plus a constant. Nothing else is knowable.
/// </summary>
public sealed class ReadOnlyFold : IParallelModulePass
{
    public string Name => "readonly-fold";
    public int Workers { get; set; } = 1;

    public void Run(Module m)
    {
        if (Workers < 1 || Workers > 64) throw new ArgumentOutOfRangeException(nameof(Workers));
        Dictionary<string, DataItem> items = new(StringComparer.Ordinal);
        foreach (DataItem d in m.Data)
        {
            if (d.ReadOnly && !d.Zero)
            {
                items[d.Name] = d;
            }
        }
        if (items.Count == 0)
        {
            return;
        }

        if (Workers > 1 && m.Functions.Count > 1)
            RunParallel(m, items);
        else
            foreach (Function f in m.Functions) Fold(f, items);
    }

    // A separate method keeps captured task state out of the serial path.
    private void RunParallel(Module module, Dictionary<string, DataItem> items)
        => FunctionWorkers.Run(module, Workers, (function, index) => Fold(function, items));

    private static void Fold(Function f, Dictionary<string, DataItem> items)
    {
            // This pass only queries definitions; no CFG is needed.
            Defs defs = PipelineAnalyses.DefsOf(f, buildCfg: false);
            foreach (Block b in f.Blocks)
            {
                for (int k = 0; k < b.Instrs.Count; k++)
                {
                    Instr i = b.Instrs[k];
                    // THE LENGTH OF AN ARRAY IN THE IMAGE -- a u8 literal, a
                    // constant table -- is its count word, which is read-only.
                    if (i.Op == Opcode.ArrayLength && i.Dest is not null && i.Operands.Count == 1)
                    {
                        Operand array = i.Operands[0];
                        for (int hops = 0; hops < 8 && array is RegOperand ar && defs.IsSingle(ar.Reg)
                             && defs.Definition(ar.Reg) is { Op: Opcode.Copy or Opcode.ZExt32 or Opcode.Trunc64 } adef; hops++)
                        {
                            array = adef.Operands[0];
                        }
                        int countAt = Target.Current.ArrayCountOffset;
                        if (array is SymOperand { Offset: 0 } named && items.TryGetValue(named.Name, out DataItem? table)
                            && countAt + 4 <= table.Bytes.Length
                            && !table.Relocs.Any(rel => rel.Offset < countAt + 4 && rel.Offset + IrTypes.Word.Bytes() > countAt))
                        {
                            // The word as the backend loads it (Select: ArrayLength).
                            long count = BitConverter.ToInt32(table.Bytes, countAt);
                            b.Instrs[k] = new Instr
                            {
                                Op = Opcode.Copy, Dest = i.Dest, Line = i.Line,
                                Operands = { new ImmOperand(count, i.Dest.Type) },
                            };
                        }
                        continue;
                    }
                    // A METADATA REFERENCE READ of a record the code names
                    // (Opcode.LoadRef, DescriptorLayout): the word's relocation
                    // says what it names -- its symbol and addend, the address
                    // a decode would give -- folded so; a word with none is
                    // null (a nullable field's 0) or a hole, left as it is.
                    if (i.Op == Opcode.LoadRef && i.Dest is not null)
                    {
                        Operand refAddress = i.Operands[0];
                        for (int hops = 0; hops < 8 && refAddress is RegOperand rr && defs.IsSingle(rr.Reg)
                             && defs.Definition(rr.Reg) is { Op: Opcode.Copy } rdef; hops++)
                        {
                            refAddress = rdef.Operands[0];
                        }
                        if (refAddress is SymOperand refSym && items.TryGetValue(refSym.Name, out DataItem? refItem) && refItem.Metadata)
                        {
                            long refAt = refSym.Offset + i.Offset;
                            if (refItem.Relocs.FirstOrDefault(rel => rel.Offset == refAt && rel.Field != DataField.None) is { Symbol: { } target } found)
                            {
                                b.Instrs[k] = new Instr
                                {
                                    Op = Opcode.Copy, Dest = i.Dest, Line = i.Line,
                                    Operands = { new SymOperand(target, found.Addend) },
                                };
                            }
                            else if (i.RefNullable && refAt >= 0 && refAt + 4 <= refItem.Bytes.Length
                                && !refItem.Relocs.Any(rel => rel.Offset < refAt + 4 && rel.Offset + RelocBytes(rel) > refAt))
                            {
                                // No relocation and a nullable field: null.
                                b.Instrs[k] = new Instr
                                {
                                    Op = Opcode.Copy, Dest = i.Dest, Line = i.Line,
                                    Operands = { new ImmOperand(0, i.Dest.Type) },
                                };
                            }
                        }
                        continue;
                    }
                    if (i.Op != Opcode.Load || i.Device || i.Dest is null || i.Dest.Type.IsFloat())
                    {
                        continue;
                    }

                    // Through single-definition copies: right after inlining
                    // the address is a parameter copied from a register
                    // copied from the symbol, and propagation has not run yet.
                    Operand address = i.Operands[0];
                    for (int hops = 0; hops < 8 && address is RegOperand r && defs.IsSingle(r.Reg)
                         && defs.Definition(r.Reg) is { Op: Opcode.Copy } def; hops++)
                    {
                        address = def.Operands[0];
                    }
                    SymOperand? sym = address as SymOperand;
                    if (sym is null || !items.TryGetValue(sym.Name, out DataItem? item))
                    {
                        continue;
                    }

                    long at = sym.Offset + i.Offset;
                    if (at < 0 || at + i.Size > item.Bytes.Length)
                    {
                        continue;
                    }
                    int relocBytes = IrTypes.Word.Bytes();
                    // A METADATA WORD UNDER A RELATIVE REFERENCE (DataReloc.Field)
                    // holds its pending distance, not its value: a plain load of
                    // it is never folded, and it is 4 bytes, not a word, wide.
                    if (item.Relocs.Any(rel => rel.Field != DataField.None && rel.Offset < at + i.Size && rel.Offset + 4 > at))
                    {
                        continue;
                    }
                    // AN OBJECT'S SYNC WORD (DataItem.HasHeader), its second
                    // header word, is the one word of it a lock writes:
                    // never folded to the zero it starts as, or IsEntered
                    // and Exit inlined over a literal read 0 while it is held.
                    if (!item.IsConstantAt(at, i.Size, relocBytes))
                    {
                        continue;
                    }
                    if (item.Relocs.Any(rel => rel.Offset < at + i.Size && rel.Offset + RelocBytes(rel) > at))
                    {
                        // THE LINKER FILLS THIS WORD, so its value is not here --
                        // but WHAT it fills it with is: a whole word read at a
                        // relocation is that symbol's address, as Builder.Address
                        // would make it. A `static readonly` table's field
                        // (Lowering.StaticArrayData) becomes the table itself,
                        // and a descriptor's own words the symbols they name.
                        if (i.Size == relocBytes && i.Dest.Type == IrTypes.Word
                            && item.Relocs.FirstOrDefault(rel => rel.Offset == at) is { Symbol: { } named } exact
                            && item.Relocs.Count(rel => rel.Offset < at + i.Size && rel.Offset + RelocBytes(rel) > at) == 1)
                        {
                            b.Instrs[k] = new Instr
                            {
                                Op = Opcode.Copy, Dest = i.Dest, Line = i.Line,
                                Operands = { new SymOperand(named, exact.Addend) },
                            };
                        }
                        continue;
                    }

                    long value = 0;
                    for (int n = i.Size - 1; n >= 0; n--)
                    {
                        value = (value << 8) | item.Bytes[at + n];
                    }
                    if (i.Signed)
                    {
                        value = i.Size switch
                        {
                            1 => (sbyte)value,
                            2 => (short)value,
                            4 => (int)value,
                            _ => value,
                        };
                    }

                    b.Instrs[k] = new Instr
                    {
                        Op = Opcode.Copy, Dest = i.Dest, Line = i.Line,
                        Operands = { new ImmOperand(value, i.Dest.Type) },
                    };
                }
            }
    }

    /// <summary>A data relocation's width: a metadata reference's 4 (DescriptorLayout), an absolute word's the word.</summary>
    private static int RelocBytes(DataReloc rel) => rel.Field != DataField.None ? 4 : IrTypes.Word.Bytes();
}
