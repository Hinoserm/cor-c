#nullable enable
using Corsac.Lang.Elf;
using Corsac.Lang.Ir;

namespace Corsac.Lang.Lto;

/// <summary>
/// THE DESCRIPTORS OF AN OBJECT, PACKED, once the link has chosen which copy
/// of each it keeps (DefinitionCoalescer). A type's descriptor is a head of
/// DescriptorLayout.HeadBytes and then its vtable, and the vtable is mostly empty: a
/// class's own virtuals are numbered above every interface's slot
/// (Binder.AssignSlots), and the interfaces it does not implement are holes.
/// A hole is a word nothing reads -- a virtual or an interface call reads a
/// slot only through a type that has it, a type test reads the display, and
/// a string or an array, which have no vtable, is told apart before any slot
/// is asked for (Lowering.AskSlot) -- so each descriptor is laid where its
/// words that are something (its header, and every word relocated or not
/// zero) fall on words no other has taken, its holes over the others'. The
/// GUI module's descriptors were two thirds holes.
///
/// HERE, NOT IN THE COMPILER: a definition several units give is proved the
/// same by the bytes and relocations under its name (DefinitionFingerprint),
/// and packed, those would be its neighbours' too, other in every unit. Once
/// the copies are chosen nothing is compared any more.
///
/// A DESCRIPTOR is a symbol in the descriptors' section
/// (DescriptorLayout.TypesSection) whose word 5 of its header holds the MARK,
/// in whole 4-byte words (DescriptorLayout.WordBytes, both targets), at
/// least DescriptorLayout.LeastBytes long, with no other symbol inside it but
/// one at its start no longer than it (an alias). Its DENSE words are its
/// header's twelve, and every other word -- display entry or slot -- that is
/// relocated or not zero; the rest are holes: display entries past its depth
/// and slots no code reads. Each section's are taken out -- a cut rounded
/// down to the section's alignment, so what follows keeps its own, the few
/// bytes left over dead and their relocations dropped -- and laid packed at
/// the section's end, each start 8-aligned (so an anchor is, and an absolute
/// slot), the first place that fits among the last Window words, the densest
/// first; the same input lays the same bytes. A metadata reference's word
/// holds its distance past its anchor until the link (DescriptorLayout), so
/// a descriptor moved whole keeps it. Not a section any relocation names by
/// the section's own name: an offset into it would no longer say what it said.
/// </summary>
public static class DescriptorPacker
{
    private const int Window = 4096;
    private const int Unit = DescriptorLayout.WordBytes;

    public static void Run(IEnumerable<ObjectFile> objects)
    {
        foreach (ObjectFile obj in objects) Pack(obj);
    }

    private sealed class Item
    {
        public required Symbol Symbol;
        public required List<Symbol> Aliases;
        public required List<Relocation> Relocs;
        public required uint[] Words;
        public required int[] Dense;
        public int Index;
        public int At;
    }

    private static void Pack(ObjectFile obj)
    {
        HashSet<string> sectionNames = new(obj.Sections.Select(s => s.Name), StringComparer.Ordinal);
        HashSet<string> named = new(StringComparer.Ordinal);
        foreach (Section s in obj.Sections)
            foreach (Relocation r in s.Relocs)
                if (sectionNames.Contains(r.Symbol)) named.Add(r.Symbol);
        foreach (Section s in obj.Sections)
        {
            if (s.Name != DescriptorLayout.TypesSection || named.Contains(s.Name) || s.HandedOver is not null) continue;
            if (!obj.Symbols.Any(x => x.Section == s && x.Size >= DescriptorLayout.LeastBytes)) continue;
            s.Load();
            PackSection(obj, s);
        }
    }

    private static void PackSection(ObjectFile obj, Section s)
    {
        List<Symbol> here = obj.Symbols.Where(x => x.Section == s).OrderBy(x => x.Offset).ThenByDescending(x => x.Size).ToList();
        Relocation[] relocs = s.Relocs.ToArray();
        Array.Sort(relocs, (a, b) => a.Offset.CompareTo(b.Offset));
        int[] offsets = relocs.Select(r => r.Offset).ToArray();
        int markAt = DescriptorLayout.HeaderWordOffset(DescriptorLayout.Mark);
        int headerFrom = DescriptorLayout.HeaderStart / Unit, headerTo = DescriptorLayout.HeadBytes / Unit;

        List<Item> items = new();
        for (int i = 0; i < here.Count; i++)
        {
            Symbol d = here[i];
            long start = d.Offset, end = d.Offset + d.Size;
            if (d.Size < DescriptorLayout.LeastBytes || d.Size % Unit != 0 || start % 8 != 0 || end > s.Length) continue;
            if (s.Bytes.ReadUInt32((int)start + markAt) != DescriptorLayout.MarkValue) continue;
            // Nothing else inside it but aliases at its start.
            List<Symbol> aliases = new();
            bool alone = true;
            foreach (Symbol x in here)
            {
                if (ReferenceEquals(x, d) || x.Offset + Math.Max(x.Size, 1) <= start || x.Offset >= end) continue;
                if (x.Offset == start && x.Size <= d.Size) aliases.Add(x);
                else { alone = false; break; }
            }
            if (!alone) continue;
            int from = LowerBound(offsets, (int)start), to = LowerBound(offsets, (int)end);
            List<Relocation> mine = new();
            bool whole = true;
            for (int k = from; k < to; k++)
            {
                Relocation r = relocs[k];
                if ((r.Offset - start) % Unit != 0) { whole = false; break; }
                mine.Add(r);
            }
            if (!whole) continue;
            if (items.Count > 0 && items[^1].Symbol.Offset + items[^1].Symbol.Size > start) continue;
            int words = (int)(d.Size / Unit);
            uint[] values = new uint[words];
            for (int k = 0; k < values.Length; k++) values[k] = s.Bytes.ReadUInt32((int)start + k * Unit);
            // Every unit a relocation covers: an absolute slot of a long-mode
            // image (--absolute-slots) is two.
            HashSet<int> relocated = new();
            foreach (Relocation r in mine)
            {
                int first = (int)((r.Offset - start) / Unit);
                relocated.Add(first);
                if (r.Kind == RelocKind.Abs64) relocated.Add(first + 1);
            }
            List<int> dense = new();
            for (int k = 0; k < words; k++)
                if (k >= headerFrom && k < headerTo || relocated.Contains(k) || values[k] != 0) dense.Add(k);
            items.Add(new Item { Symbol = d, Aliases = aliases, Relocs = mine, Words = values, Dense = dense.ToArray(), Index = items.Count });
        }
        if (items.Count < 2) return;

        // The block: densest first, each where its dense words meet none, at
        // an even unit, so every start stays 8-aligned.
        List<Item> order = items.OrderByDescending(x => x.Dense.Length).ThenBy(x => x.Index).ToList();
        List<bool> taken = new();
        List<uint> block = new();
        // NO DESCRIPTOR STARTS AT ANOTHER'S ANCHOR: a reference from the one's
        // anchor to the other's start would be 0, which a nullable field reads
        // as null (DescriptorLayout). Starts and anchors, in units.
        HashSet<int> starts = new(), anchors = new();
        int head = DescriptorLayout.HeadBytes / Unit;
        int top = 0;
        foreach (Item it in order)
        {
            int words = it.Words.Length;
            int at = Math.Max(0, top - Window) & ~1;
            for (; at < top; at += 2)
            {
                if (anchors.Contains(at) || starts.Contains(at + head)) continue;
                bool fits = true;
                foreach (int k in it.Dense)
                    if (at + k < taken.Count && taken[at + k]) { fits = false; break; }
                if (fits) break;
            }
            starts.Add(at);
            anchors.Add(at + head);
            while (taken.Count < at + words) taken.Add(false);
            while (block.Count < at + words) block.Add(0);
            foreach (int k in it.Dense)
            {
                taken[at + k] = true;
                block[at + k] = it.Words[k];
            }
            top = Math.Max(top, at + words);
            it.At = at;
        }
        int packedBytes = top * Unit;
        long before = items.Sum(x => x.Symbol.Size);
        if (packedBytes >= before) return;

        // The old ranges cut, each rounded down to the section's alignment;
        // what is left of one is dead, and its relocations go.
        // Rounded to 8 at least, so what follows keeps every start 8-aligned.
        int align = Math.Max(s.Align, 8);
        HashSet<Symbol> moving = new(ReferenceEqualityComparer.Instance);
        List<(long Start, long End)> cuts = new();
        List<(long Start, long End)> dead = new();
        foreach (Item it in items)
        {
            moving.Add(it.Symbol);
            foreach (Symbol a in it.Aliases) moving.Add(a);
            long start = it.Symbol.Offset, end = start + it.Symbol.Size;
            long cut = (end - start) / align * align;
            if (cut > 0) cuts.Add((start, start + cut));
            if (start + cut < end) dead.Add((start + cut, end));
        }
        HashSet<Relocation> movedRelocs = new(items.SelectMany(x => x.Relocs));
        List<Relocation> keptRelocs = new(s.Relocs.Count);
        foreach (Relocation r in s.Relocs)
            if (!movedRelocs.Contains(r)) keptRelocs.Add(r);
        s.Relocs.Clear();
        s.Relocs.AddRange(keptRelocs);
        foreach ((long start, long end) in dead)
            for (long k = start; k < end; k++) s.Bytes[(int)k] = 0;

        // The moving symbols out of the way while the cuts are taken.
        List<Symbol> held = obj.Symbols.Where(x => moving.Contains(x)).ToList();
        obj.Symbols.RemoveAll(x => moving.Contains(x));
        DuplicateCutter.Splice(obj, s, cuts, new HashSet<Symbol>(ReferenceEqualityComparer.Instance));

        // The block at the end, 8-aligned.
        const int blockAlign = 8;
        while (s.Bytes.Count % blockAlign != 0) s.Bytes.Add(0);
        s.Align = Math.Max(s.Align, blockAlign);
        int baseAt = s.Bytes.Count;
        foreach (uint v in block)
        {
            s.Bytes.Add((byte)v); s.Bytes.Add((byte)(v >> 8)); s.Bytes.Add((byte)(v >> 16)); s.Bytes.Add((byte)(v >> 24));
        }
        foreach (Item it in items)
        {
            long now = baseAt + (long)it.At * Unit;
            long was = it.Symbol.Offset;
            foreach (Relocation r in it.Relocs) s.Relocs.Add(r with { Offset = (int)(now + (r.Offset - was)) });
            foreach (Symbol x in held.Where(x => ReferenceEquals(x, it.Symbol) || it.Aliases.Contains(x)))
                obj.Symbols.Add(new Symbol { Name = x.Name, Section = s, Offset = now, Size = x.Size, IsFunction = x.IsFunction, Global = x.Global });
        }
    }

    private static int LowerBound(int[] sorted, int value)
    {
        int lo = 0, hi = sorted.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (sorted[mid] < value) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }
}
