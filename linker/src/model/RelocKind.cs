#nullable enable

namespace Corsac.Lang.Ir;

public enum RelocKind : byte
{
    /// <summary>The 32-bit word at Offset gets the absolute address of Symbol plus Addend.</summary>
    Abs32,
    /// <summary>The 32-bit word at Offset gets Symbol plus Addend minus the address of the word: a call or jump displacement.</summary>
    Rel32,
    /// <summary>R_386_GOT32: the offset of Symbol's GOT slot from the GOT base (PIC data access).</summary>
    Got32,
    /// <summary>R_386_PLT32: like Rel32 but through the PLT entry for Symbol when it lives in another object.</summary>
    Plt32,
    /// <summary>R_386_GLOB_DAT: a GOT slot the dynamic linker fills with Symbol's address.</summary>
    GlobData,
    /// <summary>R_386_JUMP_SLOT: a PLT GOT slot the dynamic linker fills with Symbol's address, lazily.</summary>
    JumpSlot,
    /// <summary>R_386_RELATIVE: the word gets the load base plus Addend; no symbol.</summary>
    Relative,
    /// <summary>R_386_GOTOFF: Symbol plus Addend minus the GOT base (PIC local data access).</summary>
    GotOff,
    /// <summary>R_386_GOTPC: the GOT base plus Addend minus the address of the word: the thunk that loads EBX.</summary>
    GotPc,

    /// <summary>
    /// The ABSOLUTE ADDRESS of Symbol's GOT slot, plus Addend. Not an ELF
    /// relocation at all: a non-position-independent executable knows where
    /// its own GOT is, so this is resolved here and the word it lands in is
    /// a displacement in an instruction that loads the slot.
    ///
    /// This is how an executable reaches a shared library's DATA -- a type
    /// descriptor, a static field, the thread block -- without a copy
    /// relocation (which would give it a second copy of something whose
    /// address is its identity) and without a text relocation (which would
    /// cost the shared text segment).
    /// </summary>
    GotAddr,

    /// <summary>
    /// The 64-bit word at Offset gets the absolute address of Symbol plus
    /// Addend: R_X86_64_64. An address held in data -- a vtable slot, a
    /// descriptor's pointer, a jump table entry -- in a long-mode image.
    /// </summary>
    Abs64,

    /// <summary>
    /// R_X86_64_GOTPCREL: the 32-bit displacement from the end of the field
    /// (Addend -4) to Symbol's GOT slot -- `mov r, [rip + sym@GOTPCREL]`,
    /// how long-mode code reaches what another image defines. When the link
    /// finds the symbol defined after all, the load becomes `lea r, [rip +
    /// sym]` (the GOTPCRELX relaxation) and no slot is made.
    /// </summary>
    GotPcRel,

    /// <summary>
    /// R_X86_64_32S: the 32-bit field holds Symbol plus Addend, which the
    /// processor sign-extends -- a disp32 or an imm32 in 64-bit code. What
    /// reaches a kernel linked into the top two gigabytes
    /// (0xFFFFFFFF80000000 and up) from code that is not RIP-relative.
    /// </summary>
    Abs32S,

    /// <summary>
    /// A METADATA REFERENCE (DescriptorLayout): the 32-bit word gets its
    /// target's distance from the ANCHOR of the record holding it. Until the
    /// link the word is PENDING -- its own distance past its anchor, with its
    /// field's kind in the low two bits (DescriptorLayout.Pending) -- and the
    /// addend means what an addend always does; the link writes Symbol plus
    /// Addend plus that distance minus the word's address. An identity field
    /// naming another image's record gets its loader slot's distance plus 1, a
    /// code field naming another image's function its own stub's. In an
    /// object, R_386_PC32 / R_X86_64_PC32 in a metadata section
    /// (DescriptorLayout.IsMetadataSection), RELA on both targets, where the
    /// readers make it this and the writers write it so; nowhere else.
    /// </summary>
    MetaRef,
}
