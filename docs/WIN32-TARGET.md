# The Windows target

ONE 32-BIT PROGRAM THAT RUNS, AND LOOKS RIGHT, ON EVERY 32-BIT WINDOWS: 95,
98, ME, NT 4, 2000, XP, Vista, 7, 8, 10 and 11, and under WOW64 on the 64-bit
ones. The same file, not a build per version. What it uses of Windows is
found when it runs, and it takes the best of whatever that Windows has.

This is a third platform beside the two the runtime has today: Linux (which
CORSAC's userland also speaks) and bare metal (the kernel and the ring-1
images). Nothing here changes either of them.

## The rules

1. **THE FLOOR IS WINDOWS 95.** Plain GDI, USER32, the comctl32 that ships
   with Windows 95 (4.00), and the kernel32 calls Windows 95 has. A program
   that only has the floor works fully: nothing may *require* anything newer.
2. **EVERYTHING NEWER IS FOUND AT RUN TIME AND USED WHERE IT IS BETTER.** By
   feature, never by version number: `GetProcAddress` on the module that
   would have it, `LoadLibrary` for a module that may be absent, a version
   resource where a module's version is what decides (comctl32). Version
   numbers lie (8.1 and later report 8 to a program without the manifest
   below) and service packs move features.
3. **WINDOWS DOES THE WORK.** Forms is Windows' own controls, not drawn by
   us; text is Windows' fonts; pictures are Windows' decoders where Windows
   has them. Where .NET draws something itself (ToolStrip, DataGridView,
   owner draw), it draws with GDI, through uxtheme where the system is
   themed. The stdlib's own rasterizer, FontEngine and TrueType reader are
   CORSAC's and are not used here.
4. **.NET's BEHAVIOUR IS THE SPEC**, as it is everywhere else: what a .NET
   program sees on Windows is what this one sees, Windows' differences
   included (paths, newlines, the registry).

## The image (linker)

A PE32 writer beside the ELF one; objects, link-time optimisation and
separate units do not change, only the final image does.

- `.text`, `.rdata`, `.data`, `.bss`, `.idata`, `.reloc`, `.rsrc`; file
  alignment 0x200, section alignment 0x1000; subsystem version 4.0 (the
  loader of 95 and NT 4 refuses higher); console or GUI subsystem.
- IMPORTS ONLY FROM THE FLOOR. The import directory names only what Windows
  95 has; each import gets a `jmp [IAT]` thunk so a call site stays an
  ordinary call. Anything newer is a run-time lookup (rule 2), never an
  import a missing export would stop the program loading over.
- WHAT MODERN LOADERS ASK FOR, which older ones ignore: always relocatable
  (`.reloc`, so ASLR may move it), NX-compatible (no code is written into
  data; any stub the runtime makes goes in memory it maps executable), a
  SafeSEH table naming the runtime's handlers (load configuration
  directory), and exception chains SEHOP accepts.
- THE MANIFEST (RT_MANIFEST 1), which 95 through 2000 never read: comctl32
  6 (XP's visual styles), `supportedOS` for Vista through 10 (no version
  lies, no compatibility shims), DPI awareness (`dpiAware` and
  `dpiAwareness`, per-monitor v2 where the system knows it). Icon and
  version information as the program declares them.

## DLLs

Hino, 2026-10-23: COR-C# builds 32-bit Windows DLLs, first of all CORSAC's
own OpenGL and Glide for the Windows 2000 programs its NT personality runs.
A DLL is the same image as a program, with these differences.

- EXPORTS ARE .NET's: `[UnmanagedCallersOnly(EntryPoint = "glVertex3f",
  CallConvs = new[] { typeof(CallConvStdcall) })]`, as native AOT exports
  them. The name is any the DLL must answer to, a decorated one included
  (Glide's `_grDrawTriangle@12`); the export directory lists them sorted,
  ordinals from 1. `corc compile --dll` roots a DLL at its exports, not at a
  Main: the entry it generates, DllMain, takes each export's address the way
  a program hands C a callback, so the optimiser keeps every one and treats
  it as called by code it never sees.
- IMPORTS ARE THE IMPORT DIRECTORY'S, by name, straight from `[DllImport]`:
  no import library. An object names one as `kernel32.dll!GetTickCount`
  (Pe.WindowsImports); the link gives each a `jmp [IAT]` thunk.
  `SetLastError = true` reads GetLastError.
- THE IMAGE MOVES. The code is not position-independent; `.reloc` lists
  every absolute address, so the loader can put the DLL wherever its base is
  taken, which for a DLL is usual. The base is Microsoft's linker's,
  0x10000000, unless `--base` names another.
- DllMain STARTS THE RUNTIME AND NOTHING ELSE: the loader lock is held
  while it runs, so it starts no thread and loads nothing. At
  DLL_PROCESS_ATTACH the platform library (Win32.Attach) installs its
  kernel32 hooks, takes the TLS slot and puts the loading thread's block in
  it; the module initialisers run; DllMain answers FALSE, failing the load,
  when the TEB has no slot left. At DLL_PROCESS_DETACH the slot goes back.
- AN EXPORT IS ITS TYPE'S FIRST CODE: like Main, it touches its own type on
  the way in, so the type's statics are initialised before its body reads
  them.
- THREADS THAT ARE NOT OURS: a game's thread calling an export gets a
  runtime thread block on its first call, and loses it at
  `DLL_THREAD_DETACH`. The block is found through a TLS slot (TlsAlloc) read
  straight from the thread's own block (see "The thread block"), not through
  static TLS:
  Windows 2000's and XP's loaders give a DLL loaded by LoadLibrary no static
  TLS, and Quake's engines load opengl32 that way.
- IT STAYS LOADED once loaded (it pins itself, as native AOT's do), so a
  FreeLibrary and LoadLibrary pair -- Quake 2's `vid_restart` -- finds the
  same runtime again rather than leaking a heap each time. GetModuleHandleEx's
  pin is XP's; on 2000 the DLL loads its own name once more, which only counts
  a loaded module again (Win32.Pin).
- FAULTS: Windows 2000 has no vectored handlers, so each entry from Windows
  puts an SEH registration in a slot of its frame and at the head of the
  chain, fs:[0] (Lowering.SehEnter), and takes it off on the way out. Its
  handler (Win32.Fault) sends an access violation at a null address by this
  image's own code on into Runtime.NullFault through a stub on a page of its
  own -- the faulting stack is where Windows put the context it hands over
  -- and the NullReferenceException is caught as .NET catches it. A fault in
  code that is not ours, or anything else, is searched on. An exception that
  escapes an export ends the process, as .NET's does.
- THE CALLER'S FPU CONTROL WORD STAYS: Direct3D sets single precision for
  the whole process and Microsoft's DLLs live with it; conversions already
  save and restore the word around themselves.

STATE (2026-10-23): the PE32 link, exports and imports, `.reloc`, DllMain,
the TLS-slot thread block, threads that are not ours (a block on the first
call) and the platform layer's floor are in. Tested structurally
(tests/integration/windows-dll.sh: headers, export and import directories,
thunks, checksum, and a second link at another base moving exactly the words
`.reloc` lists) and by running (tests/integration/windows-wine.sh: a 32-bit
program loads the DLL under Wine, calls each export and checks its answer).
examples/windows-cards is cards.dll in C#: Windows 2000's own sol.exe and
freecell.exe draw every card through it, and FreeCell's game 1 deals as the
published one. Four Windows threads at once in a DLL, with collections while
they all run and each block freed at DLL_THREAD_DETACH, pass five runs in
five: the collector's stop is cooperative, and a wait on a word sleeps until
it is woken -- WaitOnAddress where Windows 8 or later has it, one of a few
semaphores chosen by the word's address everywhere else (Win32.Park) -- with
a look again each second. A read through null in the DLL is caught as
NullReferenceException (Wine's trace shows the access violation and the
handler). It stays loaded once loaded: a FreeLibrary leaves it in place.

## The runtime, static or dynamic

Hino, 2026-10-23: every kind of image the compiler makes -- Linux programs
and libraries, CORSAC's own programs, Windows programs and DLLs -- takes its
runtime one of two ways, chosen when it is compiled:

- STATIC: the runtime and the class library compiled into the image, and of
  them ONLY WHAT THE IMAGE USES. A vtable slot's method is compiled once
  something reads the slot (Lowering.Slots); a runtime knob the compile was
  not given is off where it is asked, and what only it turns on -- the
  collector's checked modes, census, sampling -- is not compiled; the
  runtime makes nothing on the heap for itself, so an image that allocates
  nothing carries no collector. `corc compile --why NAME` says what required
  a method, and `--map FILE` lists an image's symbols, largest first.
  Measured 2026-10-23: a freestanding `Main() => 3` 36 KB of code (was 149),
  a Linux one 180 (was 224), cards.dll 160 (was 195).
- DYNAMIC: one runtime library the images share. On Linux and in CORSAC
  this is what `--link-shared` already does (docs/SEPARATE-SHARED-LIBRARIES.md:
  position-independent code, data through the GOT, functions through the
  PLT), and CORSAC's image builder already builds its runtime and class
  libraries so.

ON WINDOWS (made 2026-10-23):

    corc compile --windows --shared -o corsacrt.dll
    corc compile --dll --dynamic --libdir DIR-WITH-corsacrt.dll mine.cor -o mine.dll

`--windows --shared` makes the runtime DLL: the freestanding class library
and the Windows platform library compiled as its own sources (as the kernel
compiles them, whole), every global exported by its own name, functions and
data alike -- 9,080 names -- and a DllMain that starts the runtime as a
static DLL's does. 2.9 MB of code; built in 16 seconds.

A shared image this toolchain links (a shared object, the runtime DLL; not a
kernel module, which agrees with its kernel through the kernel's exports)
exports its units' native ABI contract as `__corsac_abi` (LibraryContract).
A link over such a library -- one it uses, exporting a name its objects
leave undefined -- refuses one whose metadata layout or slot encoding
(`--absolute-slots`) is not its objects', or one of ours that carries no
contract (linked before the relative metadata), naming the library. A
library offered and not used, and one not ours (a C library, a system DLL),
say nothing of the image.

`--dynamic` on Windows reads the export directory of each DLL in the library
directory (PeReader) and drops every definition one of them makes, as it
drops what a shared object exports on Linux. What the image still names of
the runtime is imported from it:

- A CALL goes through an import thunk, as any DLL's function does.
- DATA, which code reaches through a GOT slot (RelocKind.GotAddr, the code
  generation a program over shared objects already has): the import's IAT
  slot is that GOT slot, filled by the loader -- it fills a data export's
  slot with the data's address as it fills a function's. A symbol the image
  defines itself gets a slot in a small GOT of its own.
- METADATA naming an import needs nothing written (DescriptorLayout): a
  vtable's method is a relative reference to the image's own import thunk
  for it, and a descriptor's ancestor or interface another image defines is
  an identity field naming the import's IAT slot, plus 1 -- the reader goes
  through the slot. The metadata pages stay image-backed.
- A WORD HOLDING an imported address -- a static's initial pointer, and in
  the metadata only a vtable slot built with --absolute-slots, a machine
  word -- has no relocation Windows can apply. The link lists each, by RVA, with its import's slot
  (DataImports); the word keeps the addend, and the image's DllMain has the
  runtime add the slot's value before anything else of the image runs
  (Win32.FillImports), each section made writable for the while and given
  its protection back.

The image's DllMain then introduces it to the runtime (Runtime.BeginImage:
its statics, its frames), runs its module initialisers, and pins it; the
runtime's TLS slot, heap, threads and fault handling are the runtime DLL's,
and a fault in the image's code is one the runtime knows by its frames
(Runtime.KnowsCode). Measured: the test DLL 2.9 KB of code (186 static),
cards.dll 15.5 KB (160 static), and Solitaire draws with it; four threads
with collections, a NullReferenceException caught, statics only a DLL holds
kept across collections, and two DLLs over one runtime in one process
(tests/integration/windows-wine.sh). A Windows program (EXE) over it comes
with the Windows EXE.

The switch is the one the compiler has: static unless `--dynamic` says
otherwise, which takes the runtime and the class library from the shared
libraries in the library directory (`--libdir`): .so files on Linux and in
CORSAC, the runtime DLL on Windows.

## Calling Windows

- `[DllImport]` gains stdcall (WINAPI, Windows' default) on the caller's
  side; the backend already returns with `ret n` for stdcall callees
  (`Function.CalleePops`, used by COM's wrappers).
- STRINGS: the runtime's strings are UTF-16 already, which the W calls take
  as they are, and NT gets them. On 9x, where only a few W calls exist:
  - THE MICROSOFT LAYER FOR UNICODE (unicows.dll) where it is installed:
    each import with both forms is bound at start to unicows' W entry.
  - BELOW IT, THE RUNTIME'S OWN, which is what unicows does inside: the A
    call, the string converted to the system's ANSI code page
    (WideCharToMultiByte) on the way in and back (MultiByteToWideChar) on the
    way out, a character the code page cannot hold a `?` as it is there. The
    W calls 9x does have (TextOutW, ExtTextOutW, GetTextExtentPoint32W,
    MessageBoxW, lstrlenW and the few others) are called as they are, so
    text drawn on 9x stays Unicode wherever the font has the glyph.
  - WINDOW MESSAGES are the part that is more than a call: on 9x every
    window is an ANSI one, so the messages that carry text are converted
    both ways in the window procedure and in the send wrappers --
    WM_SETTEXT, WM_GETTEXT, the EDIT, LISTBOX, COMBOBOX and comctl32 ones,
    WM_CHAR (ANSI bytes, a DBCS pair for CJK, read with the keyboard
    layout's code page) and WM_IME_CHAR.
- CALLBACKS (a window procedure, an enumeration's callback) are
  `[UnmanagedCallersOnly]` stdcall functions, which exist. No exception
  ever unwinds through Windows' frames: the callback's stub catches it and
  hands it to Application.ThreadException, as .NET does.
- STRUCTS: Windows' own structures need what the compiler lacks today:
  `[StructLayout]` (Sequential, Explicit with `[FieldOffset]` for unions,
  `Pack`, `CharSet`), fixed-size buffers (`fixed char lfFaceName[32]`),
  C's field layout guaranteed for them, and `Marshal.SizeOf`.
- COM, which OLE drag and drop, the shell and the common dialogs of later
  systems need, exists: runtime- and COM-callable wrappers, BSTR, VARIANT,
  SAFEARRAY, IDispatch (compiler/src/metadata/ComDeclarations.cs).

## The thread block

The runtime finds a thread's block through GS on Linux. Windows' 32-bit
systems give user code no GS of its own and FS is the thread's Windows block,
which must not change. The block is in a TLS slot the runtime takes with
TlsAlloc, read straight from where the system keeps the slots. NT keeps them
in the TEB, at 0xE10, and the TEB's address is at fs:[0x18]; Windows 9x keeps
them in an array its thread block points to from fs:[0x2C]. Two words of
the image say which (Selector.TlsBaseSymbol), filled by DllMain from
GetVersion, and one sequence serves both with no branch:

    mov r, [tls_base]       ; 0x18 on NT, 0x2C on 9x
    mov r, fs:[r]
    add r, [tls_offset]     ; 0xE10 + 4 * slot on NT, 4 * slot on 9x
    mov r, [r]

Written by Sys.SetThreadBlock the same way. Static TLS (NT's fs:[0x2C] and
the image's TLS directory) is not used: Windows 2000's and XP's loaders give
a DLL that LoadLibrary loads none. On NT a slot past the TEB's 64 is refused
at DllMain. Calls into C swap nothing. The 9x path is not yet run on 9x:
Wine is NT.

## The platform layer: runtime/src/platforms/win32

The same classes Linux's layer has (Platform, Os, Native, Scheduler, Clock,
ThreadPool; 5,146 lines there), over kernel32 at the floor, with the better
call where the system has it:

| What | Floor (Windows 95) | Better, where present |
|---|---|---|
| Memory | VirtualAlloc, VirtualFree, VirtualProtect | |
| Threads | CreateThread; stack bounds from the thread's Windows block | |
| Waiting on a word | an event per thread, parked by address | WaitOnAddress (8) |
| Locks the runtime keeps | its own `lock cmpxchg` and the waits above | |
| Clocks | QueryPerformanceCounter, GetSystemTimeAsFileTime | GetSystemTimePreciseAsFileTime (8) |
| Files | CreateFile, ReadFile, WriteFile, FindFirstFile, SetFilePointer | GetFileAttributesEx (98, NT 4), SetFilePointerEx (2000), `\\?\` long paths (NT) |
| Console | WriteFile / WriteConsole A | WriteConsoleW (NT) |
| Faults | an SEH frame at the base of every thread: an access violation at a null address becomes a NullReferenceException, as SIGSEGV does on Linux | |
| Processes | GetCommandLine parsed as .NET parses it, CreateProcess, ExitProcess | |
| Sockets | Winsock (wsock32) | ws2_32 (98, NT 4 with it) |

The collector already stops threads cooperatively (a thread in C counts as
stopped), so nothing suspends threads from outside.

STATE (2026-10-23): runtime/src/platforms/win32/win32.cor is the bare-metal
runtime (baremetal.cor) with its hooks answered by kernel32: memory
(VirtualAlloc, VirtualFree), the time (QueryPerformanceCounter, GetTickCount
without one), the exit (ExitProcess) and standard error. `--windows` links
it in place of `--freestanding`. Every call it makes is in Windows 95's and
NT 3.51's kernel32.

## What .NET shows on Windows

`\` and drive letters in Path, case-insensitive names, `Environment.NewLine`
"\r\n", `OperatingSystem.IsWindows()`, `Environment.OSVersion` from the
real version (RtlGetVersion on NT, GetVersionEx on 9x),
`Is64BitOperatingSystem` from IsWow64Process (XP SP2) and false where that is
absent, special folders from the shell (SHGetFolderPath where shfolder.dll
is, the registry's shell folders below that: to verify on 95),
`Microsoft.Win32.Registry` over advapi32 (CORSAC's registry is CORSAC's).

## Forms today: CORSAC's, over a seat in the program

WHAT RUNS NOW (2026-10-23) is CORSAC's own Windows Forms, unchanged: the
library that draws its controls itself and talks to the GUI kernel's seat.
On Windows the seat is in the program (stdlib/src/Corsac/GUI/WinSeat.cor):
Corsac.GUI.Seat makes the same three calls -- a drawing batch written, events
read, an ioctl -- and WinSeat answers them over user32 and gdi32.

- A seat window is a Windows window with Windows' own frame: the WS_* bits
  the form gives SetFrame are the window's style. Its picture, frame
  included, is a 32-bit DIB section; the client part goes to the screen at
  Present and on WM_PAINT.
- Drawing is the seat's: rectangles, copies, lines, pictures and glyphs on
  the DIB; paths, regions and strokes by the GUI kernel's own engine and its
  scroll bars by the kernel's model, copied into
  stdlib/src/Corsac/GUI/Engine from the corsac86 tree, so a Graphics draws
  the same pixels on both.
- Events are window messages turned into the seat's records: keys with the
  character their translation typed, the pointer in window coordinates,
  paint, activation, close, the end of Windows' move and size loops,
  timers, hot keys, WM_SETCURSOR.
- The font store is the registry's font list (and FontSubstitutes); the
  theme is GetSysColor, GetSystemMetrics and the non-client fonts.
- Menus are Windows' HMENUs made from the trees Forms sends: a window's bar
  (one HMENU per window), tracked popups (TrackPopupMenuEx), a bar's keys as
  an accelerator table. A popup about to open asks the program at once
  (Seat.MenuPopupHook), as WinForms answers WM_INITMENUPOPUP. The system menu
  is the program's (Forms' SystemMenu); its Move and Size are Windows'
  keyboard loops. Beep is MessageBeep.
- Not yet: the clipboard, drag and drop, layered windows, printing pages,
  the shell's feeds; those ioctls answer ENOSYS.

`corc compile --windows app.cor -o app.exe` makes a GUI-subsystem program;
`--subsystem console` a console one. Every call they import is in Windows
2000's DLLs.

The plan below -- Forms over Windows' own controls -- is the later step.

## Forms

A Control is a window of Windows' own class, created with CreateWindowEx,
its messages through its window procedure into `WndProc(ref Message)` and
from there into .NET's events; `Handle`, `CreateParams`, `NativeWindow`,
`SetStyle`, `DefWndProc` as .NET has them.

| .NET | Windows class | Needs |
|---|---|---|
| Button, CheckBox, RadioButton, GroupBox | BUTTON | floor |
| TextBox | EDIT | floor |
| RichTextBox | RichEdit (riched32 1.0, riched20 2.0/3.0, msftedit 4.1) | floor; best found |
| Label | STATIC | floor |
| ListBox, ComboBox | LISTBOX, COMBOBOX | floor |
| ScrollBars | SCROLLBAR | floor |
| ListView, TreeView, TabControl, ProgressBar, StatusBar, ToolBar, TrackBar, NumericUpDown's arrows, ImageList | comctl32 | 4.00 (floor) |
| DateTimePicker, MonthCalendar | comctl32 | 4.70 (IE 3): what stands in below it is an open decision |
| Menus (MainMenu, ContextMenu) | HMENU | floor |
| MenuStrip, ToolStrip, StatusStrip, DataGridView | .NET draws these: GDI, uxtheme where themed | floor |
| MessageBox, OpenFileDialog, SaveFileDialog, ColorDialog, FontDialog, PrintDialog, PageSetupDialog | USER32, comdlg32 | floor; the newer dialogs (Vista's IFileDialog) where present |
| Clipboard, drag and drop | USER32, OLE | floor |
| Printing | GDI's spooler (StartDoc, StartPage) | floor |

LOOKING RIGHT EVERYWHERE: the manifest gives XP and later their visual
styles; owner-drawn parts draw through uxtheme when the window is themed and
with DrawFrameControl and DrawEdge when it is not; fonts are the system's own
(its non-client metrics and the dialog font each version uses: that is
Control.DefaultFont here, not .NET's fixed Microsoft Sans Serif), so a
program looks like 95 on 95 and like 11 on 11; DPI is followed where the
system has it (per monitor on 10, the system's below that, 96 on the
floor), with layouts scaled as .NET's AutoScaleMode scales them.

## System.Drawing

Graphics over a GDI device context at the floor; GDI is also the faster for
what both do (fills, blits, lines, text), so it stays the path for those
everywhere. What GDI cannot do is taken from what the system has:

| What | Floor | Better, where present |
|---|---|---|
| Lines, fills, polygons, paths, regions, clipping | GDI | |
| Text, fonts | GDI (HFONT, ExtTextOut, DrawText) | ClearType is Windows' own, through the same calls |
| Float coordinates, transforms | rounded to device units; transforms applied to the points | SetWorldTransform (NT); GDI+ |
| Antialiasing | drawn without, as programs of the time were | GDI+ |
| Alpha, gradients | none | AlphaBlend, GradientFill (msimg32: 98, 2000); GDI+ |
| Images | BMP, ICO, WMF, EMF from GDI; PNG (every depth, Adam7), JPEG (baseline and progressive) and GIF (its frames) from the stdlib's own decoders, shared with CORSAC (stdlib/src/System/Drawing/Imaging.cor reads only icons' PNG today) | GDI+ codecs (PNG, JPEG, GIF, TIFF): XP on, and the redistributable on 98 through 2000 |

THE CODECS ARE .NET'S SHAPE, not a private one. Pictures are read and
written through what .NET programs already call: `Image.FromFile`,
`Image.FromStream`, `new Bitmap(stream)`, `Image.Save(stream, ImageFormat)`
with `ImageFormat.Png`, `Jpeg`, `Gif`, `Bmp`, `Tiff`, `Icon`;
`ImageCodecInfo.GetImageDecoders()` and `GetImageEncoders()` with their
format ids, MIME types and extensions; `EncoderParameters` (JPEG quality,
colour depth); `GetFrameCount(FrameDimension.Time)` and
`SelectActiveFrame` for a GIF's frames; `PropertyItems` for what a file
carries (EXIF orientation, a GIF's frame delays). WPF's
`System.Windows.Media.Imaging` shape (`BitmapDecoder.Create`,
`PngBitmapDecoder`, `JpegBitmapEncoder`, `BitmapFrame`) sits on the same
codecs. Our decoders and encoders are what answers those calls wherever
GDI+ is absent, and on CORSAC everywhere; a program cannot tell which one
did.

GDI+ itself is optional everywhere: built into XP and later, a
redistributable on 98, ME, NT 4 and 2000, absent on 95.

## The processor

One program for every machine is compiled for the oldest processor it must
run on: the 486 profile (Windows 95's floor is a 386DX; native 386 code
waits on that profile's audit). Faster code on a newer processor would need
the same program to choose at run time (CPUID, then the function compiled
for that profile): a compiler feature of its own, not part of this target.

## 64-bit Windows (PE32+)

Hino, 2026-11-26: "we should be able to build 64-bit windows programs" and
64-bit DLLs. `--target x86-64` with `--windows` or `--dll` makes them, and
`--windows --shared` the 64-bit runtime DLL (`--dynamic` images over it), as
for i386. A 64-bit process cannot load a 32-bit DLL (Windows refuses it,
`ERROR_BAD_EXE_FORMAT`); a 32-bit one is used from outside the process, a
COM surrogate's way, if at all. The floor is the first 64-bit Windows, XP
x64 and Server 2003 x64. The design's research -- Microsoft's PE and x64
calling and unwinding specifications, MinGW's output disassembled, and Go's,
LLVM's, Cranelift's, GCC's, Wine's and .NET's implementations -- is in the
11-26 Windows x64 note.

- THE IMAGE (Linker.LinkPe): PE32+ -- machine 0x8664, a 240-byte optional
  header with an eight-byte ImageBase and no BaseOfData, subsystem 5.2,
  LARGE_ADDRESS_AWARE and HIGH_ENTROPY_VA with DYNAMIC_BASE; based at
  0x140000000 (a program) or 0x180000000 (a DLL), as MSVC and LLD base them;
  eight-byte import lookup and address entries (an ordinal is bit 63),
  RIP-relative `jmp [rip+slot]` thunks, DIR64 fix-ups. A 32-bit absolute
  address cannot be moved above 4 GiB and is refused.
- THE CONVENTION AT THE EDGES. The image's own code keeps System V's, which
  every pass, the stack maps and the runtime's hand-written stubs are
  written for; Windows' x64 convention is used only where Windows is met,
  as Go does it:
  - a call into Windows (Conventions.Windows64): positional RCX, RDX, R8, R9
    or XMM0-3, each float copied into its general register too for a
    variadic callee, 32 bytes of shadow space under the stack arguments;
  - a way in from Windows (Function.NativeEntry -- DllMain, the entry, an
    export's or callback's thunk, a `[StackArguments]` method, which is
    "the platform's C convention"): a stub the backend writes under the
    function's name (X64Backend.WindowsEntry) keeps RBX RBP RDI RSI R12-R15
    and XMM6-15, takes the arguments to System V's places and calls the body
    (`name$sysv`). The link sends this compiler's own direct calls to the
    body (Linker.CallBodies).
- UNWINDING. Every function has a RUNTIME_FUNCTION in .pdata and an
  UNWIND_INFO (version 1) in .xdata, read back from its prologue
  (X64Backend.Unwind): a frame is `push rbp ; mov rbp, rsp`, described as Go
  describes its functions (PUSH_NONVOL rbp, SET_FPREG), so the unwinder
  recovers RSP from RBP whatever the body pushes; a leaf's pushes and frame
  are described exactly; a way-in stub describes each register it keeps, so
  a walk up through the image's frames gives Windows' frames above their
  own registers back. A frame made after the prologue (FramePointerFree's
  cold frames) cannot be described and is not made in a Windows image.
- THE STACK. A frame of a page or more touches its pages in order before
  `sub rsp` (Encoder.ProbeStack, inline, R10 and R11), as `__chkstk` does:
  Windows grows a stack through one guard page.
- THE THREAD BLOCK: a TLS slot again, read without a branch as on i386 --
  `mov r,[base]; mov r,gs:[r]; add r,[offset]; mov r,[r]` -- where the base
  cell is 0x30 (the TEB) and the offset 0x1480 + 8k for a slot under 64, or
  the cell 0x1780 (TlsExpansionSlots) and 8(k - 64) above; written through
  TlsSetValue (Win32.SetBlock), which makes the expansion array. A thread
  that may never have had a block -- C calling in, a thread going away,
  a park -- reads it through Win32.CurrentBlock instead: the same cells, but
  0 where the thread has no expansion array (as kernelbase's TlsGetValue
  answers, read from its disassembly), and without TlsGetValue itself,
  which clears the thread's last error on every call.
- FAULTS: a vectored handler (Win32.VectoredFault; XP x64 has them, and Go
  and the CLR use them), since x64 has no registration chain. It reads the
  x64 CONTEXT and sends a null access violation in the image's code on to
  Runtime.NullFault through a stub, as Linux's long-mode handler does.
- THE RUNTIME'S STRUCTURES are the x64 ones: MEMORY_BASIC_INFORMATION (48
  bytes), SYSTEM_INFO (48), OVERLAPPED (32), handles a word, the program's
  argv and environment in words of eight.
- NOT IN A 64-BIT WINDOWS IMAGE: `--store-sequences` (a kernel's: their
  saves begin mid-function, which no unwind data describes, and a Windows
  collector stops threads where they cooperate).

TESTED by tests/integration/windows-wine64.sh under Wine: the images'
headers as objdump reads them, a program whose every line is one edge (a
null read caught, threads, a collection, frames that probe, a callback from
msvcrt's qsort, a variadic call with a double, the exit code), and the
32-bit tests' DLLs and C hosts built for x64, alone and over the 64-bit
runtime DLL.

## Testing

Wine on the build host first (Hino, 2026-10-23), the Windows host where Wine
is not enough. Fedora's Wine 11 runs 32-bit programs through its WoW64 build
(/usr/lib64/wine-wow64); a prefix it makes has an empty syswow64 when its
first boot is cut short, and a 32-bit program then stops with "could not
load kernel32.dll": copying /usr/lib64/wine-wow64/wine/i386-windows into the
prefix's syswow64 mends it. With no desktop, Xvfb on a TCP display
(`Xvfb :57 -nolisten unix -listen tcp`, DISPLAY=localhost:57) runs the GUI
programs, and ImageMagick's `import -window root` takes their picture.

Each system in the list is its own test: 95, 98, ME, NT 4, 2000, XP, Vista,
7, 8, 10 and 11, and the WOW64 ones. They run on real machines and VMs, and
CORSAC's NT personality, which runs real Windows 2000 programs, is one of
them.

## Open decisions

Decided for the DLLs (Hino, 2026-10-23): they load on 9x too. The runtime
is linked statically or dynamically as the compile says, for every kind of
image the compiler makes -- Linux programs and libraries, Windows programs
and DLLs, CORSAC's own programs: static carries only what the image reaches,
dynamic shares one runtime library. OpenGL (a replacement opengl32.dll or an
ICD) and Glide are not decided here; the compiler builds whichever is chosen.

For the programs:

- What stands in for DateTimePicker and MonthCalendar on comctl32 4.00
  (Windows 95 without Internet Explorer 3).

Decided: unicows.dll where installed and the runtime's own A/W layer below
it; the system's font as the default; PNG, JPEG and GIF from our own
decoders wherever GDI+ is absent.

## Order of work

0. DLLs first (2026-10-23): the PE32 link with exports, imports and
   `.reloc`, the thread block through a TLS slot, threads that are not
   ours, the platform layer's floor, DllMain, several threads and thread
   detach, faults, pinning (done, and cards.dll runs Solitaire); then
   opengl32 and Glide.
1. The image, stdcall and A/W imports, the thread block, struct layout:
   a console "hello" that runs on 95 and on 11.
2. The platform layer: the language suite passing on Windows.
3. System.Drawing over GDI, then the run-time upgrades.
4. CORSAC's Forms over a seat in the program (done 2026-10-23: a Forms
   program and a console program run under Wine; Windows 2000's imports).
5. Forms over Windows' controls.
