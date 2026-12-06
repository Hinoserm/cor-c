#nullable enable
namespace Corsac.Lang;

/// <summary>
/// Turns generic declarations into ordinary ones by making a copy per set of
/// type arguments.
///
/// This runs BEFORE binding, as a source-to-source rewrite: <c>Box&lt;int&gt;</c>
/// becomes a real type named <c>Box$int</c> with every <c>T</c> replaced, and
/// the reference is rewritten to name it. Everything downstream — the binder,
/// layout, code generation — then sees only concrete types and needs to know
/// nothing about generics at all.
///
/// Specialising rather than boxing is the right trade WITH an optimiser,
/// because it is what makes inlining and devirtualisation possible: a
/// <c>Box&lt;int&gt;</c> holds an int, not a pointer to one. It costs code size,
/// which is the cheapest thing we have.
/// </summary>
public sealed class Monomorphiser
{
    private readonly Dictionary<string, TypeDecl> _generic = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TypeDecl> _made = new(StringComparer.Ordinal);

    /// <summary>
    /// The names in _made that are a struct or an enum: all a substitution
    /// asks of them (Sub), kept apart so that _made -- every declaration of
    /// the unit -- can be let go when the run is over, while deferred members
    /// still have this monomorphiser to be made by (MakeMembers).
    /// </summary>
    private readonly HashSet<string> _madeValue = new(StringComparer.Ordinal);

    /// <summary>Each template's members as this round read them, for the copies it deferred (MakeMembers).</summary>
    private readonly Dictionary<TypeDecl, List<MemberDecl>> _templateMembers = new(ReferenceEqualityComparer.Instance);

    /// <summary>The names those members are declared under, one set a template a round (MemberNames).</summary>
    private readonly Dictionary<TypeDecl, HashSet<string>> _templateNames = new(ReferenceEqualityComparer.Instance);
    private readonly List<CompileError> _errors = new();
    private readonly string _file;
    private readonly Action<string>? _requireDeclaration;
    private readonly Metadata.DeclarationBatch _templateBatch = new();
    private readonly Queue<Job> _pending = new();

    /// <summary>One specialisation waiting to be made.</summary>
    private readonly record struct Job(
        TypeDecl Template,
        List<TypeRef> Args,
        string Name,
        bool External,
        string? Canon);

    /// <summary>The names asked of the declarations already (GenericPath): once each.</summary>
    private readonly HashSet<string> _demanded = new(StringComparer.Ordinal);

    /// <summary>Whether this compilation is building a library of its own.</summary>
    private bool _library;

    /// <summary>
    /// Type arguments that are one machine word in the integer bank, and
    /// therefore share compiled code. See TypeDecl.Canon.
    /// </summary>
    public const string CanonName = "__canon";

    /// <summary>
    /// How many specialised types this process has made, and how many members
    /// they carried: what a unit's imported generics cost, printed with the
    /// declaration statistics.
    /// </summary>
    public static long Specialisations => System.Threading.Interlocked.Read(ref Corsac.UnitScope.Current.Specialisations);
    public static long SpecialisedMembers => System.Threading.Interlocked.Read(ref Corsac.UnitScope.Current.SpecialisedMembers);

    /// <summary>
    /// How many of those specialised types had their members deferred
    /// (MembersLater), and how many members were made for them afterwards
    /// because something asked: SpecialisedMembers counts only the members
    /// made with their type.
    /// </summary>
    public static long DeferredSpecialisations => System.Threading.Interlocked.Read(ref Corsac.UnitScope.Current.DeferredSpecialisations);
    public static long MembersMadeLater => System.Threading.Interlocked.Read(ref Corsac.UnitScope.Current.MembersMadeLater);

    /// <summary>How many of the deferred ones were copies per argument, whose bodies were deferred with them (BodiesLater).</summary>
    public static long DeferredWithBodies => System.Threading.Interlocked.Read(ref Corsac.UnitScope.Current.DeferredWithBodies);

    /// <summary>Names that are NOT a machine word: narrower, or in the other bank.</summary>
    private static readonly HashSet<string> Narrow = new(StringComparer.Ordinal)
    {
        "bool", "byte", "sbyte", "short", "ushort", "int", "uint", "char", "float", "double",
    };

    /// <summary>Every struct and enum declared here, which are not words either.</summary>
    private readonly HashSet<string> _byValue = new(StringComparer.Ordinal);

    /// <summary>
    /// The unit's value types as the caller of Specialise or Rehost holds
    /// them, read beside _byValue and never written: copied in, they were the
    /// whole unit's struct and enum names again for every method copy made.
    /// </summary>
    private HashSet<string>? _byValueAlso;

    /// <summary>Whether a name is a struct or an enum declared here, or one the caller named.</summary>
    private bool ByValue(string name) => name == "decimal" || _byValue.Contains(name) || _byValueAlso?.Contains(name) == true;

    /// <summary>Names declared as a class or interface, which always are.</summary>
    private readonly HashSet<string> _byRef = new(StringComparer.Ordinal);

    /// <summary>
    /// Every type declared here, by the path that names it: `Section` for one
    /// written at the top level, `ImageFile.Section` for one written inside.
    /// </summary>
    private readonly HashSet<string> _paths = new(StringComparer.Ordinal);

    /// <summary>
    /// The same paths by their last two parts, `scope` and simple `name`
    /// (AddPath): asking whether `scope.name` is a type is the walk outwards
    /// every type argument makes, and spelling the string only to look it up
    /// was most of what Path and Named allocated.
    /// </summary>
    private readonly HashSet<(string Scope, string Name)> _pathParts = new();

    private void AddPath(string path)
    {
        if (!_paths.Add(path)) return;
        // A path made after a nearer-name answer was kept may be the nearer
        // name now (NearerThanAlias): the answers are asked again.
        _nearerThanAlias.Clear();
        int dot = path.LastIndexOf('.');
        if (dot > 0) _pathParts.Add((path[..dot], path[(dot + 1)..]));
    }

    /// <summary>
    /// The program's declared types by path, and every namespace or type
    /// one is inside: what a name at the front of a qualifier may be before
    /// an alias of that name is (QualifierOf). Not the class library's,
    /// whose global types .NET keeps inside System.
    /// </summary>
    private readonly HashSet<string> _programScopes = new(StringComparer.Ordinal);

    private void AddProgramScopes(string path) => LibraryNamespaces.AddScopes(_programScopes, path);

    /// <summary>
    /// The class library's top-level types not declared public, by path: what
    /// C# never shows another assembly, so a program's using directives
    /// bring in none of them (Named; Binder.HiddenFromProgram). System.Threading's internal `Named`, beside
    /// Corsac.Lang.RegAlloc's under the implicit `using System.Threading`,
    /// made the program's name ambiguous, and so no type at all.
    /// </summary>
    private readonly HashSet<string> _libraryInternal = new(StringComparer.Ordinal);

    /// <summary>Whether `scope + "." + name` is a type path, without making that string for a simple name.</summary>
    private bool HasPath(string scope, string name)
        => name.IndexOf('.') < 0 && scope.Length > 0 ? _pathParts.Contains((scope, name)) : _paths.Contains(scope + "." + name);

    /// <summary>
    /// Nested types by their simple name, null where more than one shares it.
    /// The checker keeps the same index and for the same reason.
    /// </summary>
    private readonly Dictionary<string, string?> _soleNested = new(StringComparer.Ordinal);

    /// <summary>The type whose declaration is being rewritten, spelled in full.</summary>
    private string _scope = "";

    /// <summary>
    /// The namespace and the using directives of whatever is being rewritten.
    ///
    /// A type argument is spelled so it means the same thing read from
    /// anywhere, which is what keeps `List<Block>` in Corsac.Lang.Opt and
    /// `List<Block>` in Corsac.Lang two different lists -- and the only thing
    /// that knows which Block is meant is the file the instantiation was
    /// written in, which is where its aliases and imports are.
    /// </summary>
    private string _inNamespace = "";
    private FileScope? _usings;

    public IReadOnlyList<CompileError> Errors => _errors;

    public Monomorphiser(string file, Action<string>? requireDeclaration = null)
    {
        _file = file;
        _requireDeclaration = requireDeclaration;
    }

    /// <summary>
    /// One copy of a generic METHOD, with its type arguments put in.
    ///
    /// The same rewrite a generic type gets, applied to a single member: every
    /// T in the signature and the body becomes what T was inferred to be, the
    /// copy is renamed so the call site can name it, and its type parameters
    /// are gone -- it is an ordinary method now.
    ///
    /// Driven from outside because only the CHECKER knows what T is: a call
    /// says `list.Where(n => n.Ready)` and never says Node anywhere.
    /// </summary>
    /// <param name="valueTypes">The names of the unit's structs and enums,
    /// specialisations included: a `T?` over one of them stays the value
    /// type (Sub's rule for an unconstrained T), which this copy cannot tell
    /// from the arguments' names alone.</param>
    /// <summary>
    /// A hoisted generic local function carried into a copy of the method it
    /// was written in (Frontend.RehostLocals): the copy's type arguments put
    /// in for its type parameters, the function's own type parameters kept.
    /// </summary>
    public static MethodDecl Rehost(MethodDecl local, IReadOnlyList<TypeParam> outer, IReadOnlyList<TypeRef> args,
                                    string name, HashSet<string>? valueTypes = null)
    {
        Monomorphiser m = new("<rehost>");
        m._byValueAlso = valueTypes;
        Dictionary<string, TypeRef> map = new(StringComparer.Ordinal);
        for (int i = 0; i < outer.Count && i < args.Count; i++)
        {
            m.Settled(args[i]);
            map[outer[i].Name] = args[i];
            if (outer[i].Struct) m._structParams.Add(outer[i].Name);
        }
        MethodDecl made = (MethodDecl)m.RewriteMember(local, map, local.Name);
        made.Name = name;
        // A TYPE PARAMETER IT CARRIED FOR WHAT IS AROUND IT (CarriedTypeParams)
        // is put in here with the rest: the copy's captures are of the type
        // itself, and a parameter left over is one no call could infer.
        if (local.CarriedTypeParams.Count > 0)
        {
            made.WritableTypeParams.RemoveAll(tp => map.ContainsKey(tp.Name) && local.CarriedTypeParams.Contains(tp.Name));
            made.CarriedTypeParams = local.CarriedTypeParams.Where(n => !map.ContainsKey(n)).ToList();
        }
        return made;
    }

    public static MethodDecl Specialise(MethodDecl template, IReadOnlyList<TypeRef> args, string name,
                                        HashSet<string>? valueTypes = null, bool classDictionary = false)
    {
        Monomorphiser m = new("<specialise>");
        m._byValueAlso = valueTypes;
        Dictionary<string, TypeRef> map = new(StringComparer.Ordinal);

        for (int i = 0; i < template.TypeParams.Count && i < args.Count; i++)
        {
            m.Settled(args[i]);
            map[template.TypeParams[i].Name] = args[i];
            m._paramInfo[template.TypeParams[i].Name] = template.TypeParams[i];
            if (template.TypeParams[i].Struct) m._structParams.Add(template.TypeParams[i].Name);
        }

        // A SHARED METHOD COPY (CopyName): which of its type parameters only
        // run time knows, for the tests of interfaces over them (Shaped).
        for (int i = 0; i < template.TypeParams.Count && i < args.Count; i++)
        {
            if (args[i].CanonIndex <= -2)
            {
                (m._shapeParams ??= new(StringComparer.Ordinal))[template.TypeParams[i].Name] = i;
            }
        }

        // A DICTIONARY, too, for a canonical class's generic method's copy
        // (ClassDictionary): what it makes over the class's parameters and
        // its own together, which only its caller can name for each
        // instantiation of the class.
        if (m._shapeParams is not null || SharedMethodCopy(name) > 0) m._needs = new List<TypeRef>();
        m._classDictionary = classDictionary && m._needs is not null;
        m._classShape = m._classDictionary && !template.Mods.HasFlag(Mods.Static);
        MethodDecl made = (MethodDecl)m.RewriteMember(template, map, template.Name);

        // AN ITERATOR'S MACHINE OVER WHAT ONLY RUN TIME KNOWS: one more entry
        // of the dictionary, its face as written, marked as the machine of
        // the copy its caller names (Binder.SpeltFor), which the caller's
        // type context holds as that instantiation's (Lowering.MachineVariant).
        if (m._needs is not null && m._shapeParams is not null && template.Body is { Iterator: true }
            && template.Returns is { Args.Count: > 0, ArrayRank: 0, PointerDepth: 0 } returns)
        {
            TypeRef machineFace = new() { Name = returns.Name, Arguments = returns.Args.ToList(), Line = returns.Line, Col = returns.Col, MadeFor = "copy" };
            made.MachineNeed = m.Need(machineFace, array: false);
        }
        // AN ASYNC METHOD'S TASK, likewise: its Task<X> over what only run
        // time knows, which the kickoff stamps the task with. Over object it
        // was a Task<object>, which a Task<string> refused.
        if (m._needs is not null && m._shapeParams is not null && template.Mods.HasFlag(Mods.Async) && template.Body is not null
            && template.Returns is { Args.Count: 1, ArrayRank: 0, PointerDepth: 0 } awaited
            && (awaited.Name.Contains('.') ? awaited.Name[(awaited.Name.LastIndexOf('.') + 1)..] : awaited.Name) is "Task" or "ValueTask")
        {
            TypeRef taskFace = new() { Name = "Task", Arguments = awaited.Args.ToList(), Line = awaited.Line, Col = awaited.Col };
            made.TaskNeed = m.Need(taskFace, array: false);
        }

        made.WritableTypeParams.Clear();
        made.Name = name;
        // ITS OWN FILE'S USING DIRECTIVES, as RewriteDecl gives each member:
        // a copy with none was read in its type's first file, and a generic
        // method in another part of a partial class -- Lowering's OnOwnState,
        // its file's `using Corsac.Lang.X86` -- could not name what it calls.
        made.Scope = template.Scope;
        made.Namespace = template.Namespace;
        made.Made = template.Made;
        // ONE LIST FOR EVERY ROUND'S COPY OF IT, empty or not: the binder adds
        // what the copy's own calls need (Binder.NoteCopyNeeds).
        made.CopyNeeds = m._needs;
        made.CopyParams = m._needs is null ? null : template.TypeParams.Select(p => p.Name).ToList();

        // A COPY IS NEVER VIRTUAL. A generic virtual method has no slot for its
        // copies to take (MethodSymbol.GenericVirtual): a call reaches them
        // through a dispatch by type, and a copy left `virtual` or `override`
        // was given a slot of its own -- a different vtable in every unit
        // that happened to make a different set of copies.
        //
        // NOR AN EXPLICIT IMPLEMENTATION, for the same reason: the interface
        // member it implements is the generic one, which the dispatch finds by
        // the template; the copy is an ordinary method of its class, found by
        // its own name.
        const Mods dispatch = Mods.Virtual | Mods.Override | Mods.Abstract;
        if ((made.Mods & dispatch) == 0 && made.ExplicitInterface is null)
        {
            return made;
        }

        MethodDecl plain = new()
        {
            Name = made.Name, Mods = made.Mods & ~dispatch, Returns = made.Returns, IsCtor = made.IsCtor,
            Body = made.Body, Init = made.Init, VtableSlotHint = -1, NotNullIfNotNull = made.NotNullIfNotNull,
            ExplicitInterface = null, Line = made.Line, Col = made.Col,
            LocalCopy = made.LocalCopy, File = made.File, TemplateIndex = made.TemplateIndex,
            Scope = made.Scope, Namespace = made.Namespace, OwnedImplementation = made.OwnedImplementation,
            AutoAccessor = made.AutoAccessor, NeverReturnsByText = made.NeverReturnsByText, End = made.End,
            PartialWithoutBody = made.PartialWithoutBody, PreinitField = made.PreinitField,
        };
        if (made.Attributes.Count > 0) plain.WritableAttributes.AddRange(made.Attributes);
        plain.WritableParams.AddRange(made.Params);
        plain.CopyNeeds = made.CopyNeeds;
        plain.CopyParams = made.CopyParams;
        plain.MachineNeed = made.MachineNeed;
        plain.TaskNeed = made.TaskNeed;
        return plain;
    }

    /// <summary>
    /// WHAT A SHARED METHOD COPY OF THIS TEMPLATE AT THESE ARGUMENTS MAKES OVER
    /// THE ONES ONLY RUN TIME KNOWS (MethodDecl.CopyNeeds), as the template
    /// writes them: the copy's dictionary, which a call from a shared class's
    /// code fills from that class's type context (Binder, CallExpr.HiddenNeeds).
    /// The same rewrite Specialise makes, so the same list in the same order.
    /// </summary>
    public static List<TypeRef> CopyNeedsOf(MethodDecl template, IReadOnlyList<TypeRef> args, bool classDictionary = false)
        => Specialise(template, args, classDictionary ? "<needs>" + HiddenTypeArgumentsMark + args.Count : "<needs>",
            null, classDictionary).CopyNeeds ?? new List<TypeRef>();

    /// <summary>
    /// WHETHER A COPY OF A GENERIC METHOD OF `owner` TAKES A DICTIONARY WITH
    /// EVERY ARGUMENT KNOWN: a canonical class copy's generic method, whose
    /// class arguments only run time knows, so `new Derived<T, K>()` in it is
    /// its caller's to name for each instantiation (NeedDictionary). The
    /// exclusions hidden arguments have: a generic virtual method (dispatch
    /// hands nothing more), async, an iterator.
    /// </summary>
    public static bool ClassDictionary(TypeDecl? owner, MethodDecl template)
        => owner is { CanonMadeWritten: not null } && template.TypeParams.Count > 0
        && (template.Mods & (Mods.Virtual | Mods.Override | Mods.Abstract | Mods.Async)) == 0
        && template.ExplicitInterface is null && template.Body is not { Iterator: true };

    /// <summary>
    /// A dictionary entry's identity: its spelling, which keeps __canon(0) and
    /// an erased __canon apart, and its mark (TypeRef.MadeFor): a struct's
    /// context token and its box's descriptor are two entries.
    /// </summary>
    internal static string NeedKey(TypeRef r) => r.MadeFor is null ? Spelling(r) : "<" + r.MadeFor + ">" + Spelling(r);

    /// <summary>A type-context entry's identity: a plain entry its text, a marked one (TypeRef.MadeFor) apart.</summary>
    internal static string EntryKey(TypeRef t) => t.MadeFor is null ? t.ToString() : "<" + t.MadeFor + ">" + t.ToString();

    /// <summary>The name a specialised method gets, readable on purpose.</summary>
    public static string MethodName(string baseName, IReadOnlyList<TypeRef> args)
        => MangledName(baseName, args.ToList());

    /// <summary>What a shared method copy's name ends with, before the count of its hidden arguments.</summary>
    public const string HiddenTypeArgumentsMark = "$__targs";

    /// <summary>
    /// THE NAME OF A GENERIC METHOD'S COPY: its name, its arguments and the
    /// member's place -- two overloads specialise at one T -- and, for a
    /// SHARED METHOD COPY, a mark and how many type parameters it has.
    ///
    /// A shared method copy is the one a shared generic copy's code calls
    /// with a type argument only run time knows (Type.CanonParam): its body
    /// is the copy over object, as every such call reached before, but it is
    /// given each type argument's descriptor as a hidden argument after the
    /// declared ones (Lowering.HiddenTypeArguments), so that `x is IList<U>`
    /// in it asks the object for the IList of what U is for this call
    /// (Runtime.ShapedAs). The mark is in the NAME because the name is what
    /// every unit agrees on: a caller and the copy it reaches, compiled
    /// anywhere, both read the hidden arguments' count off it
    /// (SharedMethodCopy). A copy over object called with object meant is
    /// the plain one, as it always was.
    /// </summary>
    public static string CopyName(string baseName, IReadOnlyList<TypeRef> args, int member, bool dictionary = false)
    {
        string name = MethodName(baseName, args) + "$" + member;
        return Interned.Name(dictionary || args.Any(a => a.CanonIndex <= -2) ? name + HiddenTypeArgumentsMark + args.Count : name);
    }

    /// <summary>Whether a type is, or holds, a word only run time knows (__canon, or an argument marked as one).</summary>
    public static bool MentionsCanon(TypeRef r)
    {
        if (r.CanonIndex != -1 || r.Name.Contains(CanonName, StringComparison.Ordinal)) return true;
        foreach (TypeRef a in r.Args) if (MentionsCanon(a)) return true;
        return false;
    }

    /// <summary>How many hidden type arguments a method copy takes (CopyName): 0 for any other method.</summary>
    public static int SharedMethodCopy(string name)
    {
        int at = name.LastIndexOf(HiddenTypeArgumentsMark, StringComparison.Ordinal);
        if (at < 0) return 0;
        int count = 0;
        for (int i = at + HiddenTypeArgumentsMark.Length; i < name.Length; i++)
        {
            if (name[i] < '0' || name[i] > '9') return 0;
            count = count * 10 + (name[i] - '0');
        }
        return count;
    }

    public static CompilationUnit Expand(CompilationUnit unit, string file, out IReadOnlyList<CompileError> errors)
        => Expand(unit, file, false, out errors);

    public static CompilationUnit Expand(CompilationUnit unit, string file, bool library, out IReadOnlyList<CompileError> errors,
        Action<string>? requireDeclaration = null)
    {
        Monomorphiser m = new(file, requireDeclaration) { _library = library };
        CompilationUnit result = m.Run(unit);
        errors = m._errors;
        return result;
    }

    /// <summary>
    /// Whether one compiled copy can serve this type argument.
    ///
    /// A reference is an address, and so is an array; long, ulong and a pointer
    /// are the same width in the same register bank. Every load, store, array
    /// stride and field offset comes out identical, so the instructions for
    /// <c>List&lt;string&gt;</c> ARE the instructions for <c>List&lt;long&gt;</c>.
    ///
    /// Anything narrower, anything in the float bank, and anything held BY VALUE
    /// is not: a struct has a size of its own and an int is four bytes, so the
    /// strides differ and the code genuinely has to differ with them.
    ///
    /// Answers NO when it cannot tell. A wrong yes shares code between two
    /// layouts and corrupts memory a long way from here; a wrong no compiles a
    /// copy that was not needed, which costs bytes and nothing else.
    /// </summary>
    /// <summary>
    /// A type name written inside one type, spelled so it means the same thing
    /// read from anywhere: `Section` inside ImageFile becomes
    /// `ImageFile.Section`.
    ///
    /// The walk is C#'s -- this type, then the type it was written inside, out
    /// to the top level -- with the same last resort the checker uses: a nested
    /// name that belongs to exactly one type in the program is taken to mean
    /// that one. Anything already qualified, and anything that is a top-level
    /// type, is returned untouched.
    /// </summary>
    private TypeRef Qualify(TypeRef r)
    {
        // SPELT WHERE IT WAS WRITTEN already: a type argument, and every copy
        // made of it in substituting it, is never read again from the scope of
        // the template it was spliced into (Settled). Read again, a program's
        // `Version` inside ReadOnlyCollection<T> -- declared in a namespace
        // beneath System -- became System.Version, and the copy's interfaces
        // were IList<System.Version>.
        if (_settled.Contains(r))
        {
            return r;
        }
        List<TypeRef> args = r.Args.Count == 0 ? r.Args : r.Args.Select(Qualify).ToList();
        List<TypeRef>? useArgs = r.UseArgs?.Select(Qualify).ToList();
        string full = KeywordSpelling(Path(r.Name));

        if (ReferenceEquals(args, r.Args) && ReferenceEquals(useArgs, r.UseArgs) && full == r.Name)
        {
            return r;
        }

        return new TypeRef
        {
            Name = full,
            Arguments = args,
            ArrayRank = r.ArrayRank,
            Nullable = r.Nullable,
            ElementNullable = r.ElementNullable,
            InnerNullable = r.InnerNullable,
            PointerDepth = r.PointerDepth,
            TupleNames = r.TupleNames,
            UseArgs = useArgs,
            Written = r.Written,
            // WRITTEN WITH ITS NAMESPACE and trimmed of it (Path):
            // `List<System.Exception>` with no `using System` -- the checker
            // sees the bare name through the namespace it was written with,
            // as it sees a generic copy's (Constructed).
            Qualifier = r.Qualifier ?? (r.Written && full.Length < r.Name.Length && r.Name.EndsWith("." + full, StringComparison.Ordinal)
                ? QualifierOf(r.Name) : null),
            Line = r.Line,
            Col = r.Col,
            AliasName = r.AliasName,
            AliasLevel = r.AliasLevel,
        };
    }

    /// <summary>
    /// C#'S KEYWORD FOR A TYPE AND .NET'S NAME FOR IT ARE ONE TYPE, and one
    /// specialisation: `List<Int32>` is `List<int>` and `List<System.Decimal>`
    /// is `List<decimal>`, spelt the keyword's way as the checker spells a
    /// type it works out (Binder.NameOf). Mangled as written, they were two
    /// classes that converted to nothing. A program's own type of such a name
    /// has been moved aside and is spelt otherwise.
    /// </summary>
    private static string KeywordSpelling(string name)
    {
        string bare = name.StartsWith("System.", StringComparison.Ordinal) ? name[7..] : name;
        return bare switch
        {
            "Boolean" => "bool", "SByte" => "sbyte", "Byte" => "byte",
            "Int16" => "short", "UInt16" => "ushort", "Int32" => "int", "UInt32" => "uint",
            "Int64" => "long", "UInt64" => "ulong", "IntPtr" => "nint", "UIntPtr" => "nuint",
            "Single" => "float", "Double" => "double", "Decimal" => "decimal", "Char" => "char",
            "String" => "string", "Object" => "object",
            _ => name,
        };
    }

    /// <summary>Where a simple name points from the scope being rewritten.</summary>
    private string Path(string name)
    {
        // A DOTTED NAME MAY STILL BE RELATIVE. `Lang.TypeRef` written inside
        // Corsac is Corsac.Lang.TypeRef, and taking it as written mangled
        // `List<Lang.TypeRef>` and `List<Corsac.Lang.TypeRef>` into two names
        // for one type -- which then would not convert to each other.
        // OUTWARDS FROM WHERE IT WAS WRITTEN, and then from the namespace it
        // was written in -- the same walk the checker makes, and it has to be
        // the same or a type argument is mangled under one name and looked for
        // under another.
        foreach (string from in new[] { _scope, _inNamespace })
        {
            for (string at = from; at.Length > 0; )
            {
                if (HasPath(at, name))
                {
                    return at + "." + name;
                }

                if (Named(at, name) is string there)
                {
                    return there;
                }

                int cut = at.LastIndexOf('.');
                at = cut < 0 ? "" : at[..cut];
            }
        }

        // A BARE `Type` IS System.Type as the checker reads one (Binder.
        // MeansSystemType), spelt with its namespace, as a copy made over a
        // Type is (Binder.NameOf): in the class library's code always, which
        // never sees the program's types, and in the program's where System
        // is in scope and nothing nearer is called Type. System.Type is the
        // compiler's own and declared nowhere, so the last resort below took
        // the one Type the program declared, in whatever namespace: a
        // program's Mine.Type made the library's Dictionary<string, Type> a
        // dictionary of it, and the compiler's own Corsac.Lang.Type did the
        // same in its build.
        bool systemType = name == "Type" && (_libraryCode || SystemInScope());
        if (systemType && _libraryCode)
        {
            return "System.Type";
        }

        // THE PROGRAM'S OWN TYPE where it took a library type's name and was
        // moved aside (MoveAside): the program's code finds it; the library's
        // code, and every copy spelled in it, the library's.
        if (!_libraryCode && _movedAside.TryGetValue(name, out string? mine))
        {
            return mine;
        }

        if (_paths.Contains(name))
        {
            return name;
        }

        if (Named("", name) is string outermost)
        {
            return outermost;
        }

        if (systemType)
        {
            return "System.Type";
        }

        // WRITTEN WITH ITS NAMESPACE, a library type is still the one the
        // checker finds without it: the library declares its types with no
        // namespace, and the checker trims a qualifier that names no type
        // (Binder.NamesType). Kept as written, `(System.Text.StringBuilder,
        // int)` was mangled one way where it was written and another where
        // the checker closed a template over the tuple it resolved -- and
        // List<T>.Enumerator over it was named by neither, left as the
        // template, with its MoveNext undefined at the link.
        for (int dot = name.IndexOf('.'); dot > 0; dot = name.IndexOf('.', dot + 1))
        {
            if (_paths.Contains(name[..dot]))
            {
                break;                          // a type's nested name, not a namespace
            }
            string rest = name[(dot + 1)..];
            if (_paths.Contains(rest))
            {
                return rest;
            }
        }

        // NOT YET LOADED IS NOT ABSENT. A type's private nested `Entry`, its
        // declaration read from the index only where something asks for it,
        // was missing from a unit that rewrote the type's field
        // `Dictionary<..., Entry>`, and the one other nested `Entry` that unit
        // had loaded -- DeclarationCatalog's -- was taken as the sole one: two
        // layouts of the field's initialiser at the link, in whichever build
        // happened to load them in that order. Asked of the index first, scope
        // by scope; a demand reruns the pass with it loaded.
        if (_requireDeclaration is not null && name.IndexOf('.') < 0)
        {
            foreach (string from in new[] { _scope, _inNamespace })
            {
                for (string at = from; at.Length > 0; )
                {
                    Demand(at + "." + name);
                    int cut = at.LastIndexOf('.');
                    at = cut < 0 ? "" : at[..cut];
                }
            }
        }

        return _soleNested.TryGetValue(name, out string? sole) && sole is not null ? sole : name;
    }

    /// <summary>
    /// Whether the namespace System is in scope where the name being spelt
    /// was written: it encloses that place, or a using directive in force
    /// there imports it (Binder.NamespaceInScope).
    /// </summary>
    private bool SystemInScope()
    {
        if (_inNamespace == "System" || _inNamespace.StartsWith("System.", StringComparison.Ordinal)) return true;
        if (_usings is null) return false;
        foreach ((string In, string Namespace) import in _usings.Imports)
            if (import.Namespace == "System" && (import.In.Length == 0 || import.In == _inNamespace
                || _inNamespace.StartsWith(import.In + ".", StringComparison.Ordinal)))
                return true;
        return false;
    }

    /// <summary>Asks the declaration index for one type, once, recording what it must load.</summary>
    private void Demand(string key)
    {
        if (_requireDeclaration is null || _demanded.Contains(key)) return;
        string kept = key.Substring(0);
        _demanded.Add(kept);
        try { _requireDeclaration(kept); }
        catch (Metadata.DeclarationDemand demand) { _templateBatch.Add(demand); }
    }

    /// <summary>
    /// What the using directives written in one namespace make this name mean:
    /// an alias first, and then the namespaces imported there -- exactly one of
    /// which may have it, or the name is ambiguous and means nothing.
    /// </summary>
    private string? Named(string at, string name)
    {
        if (_usings is null)
        {
            return null;
        }

        foreach ((string In, string Alias, string Target) alias in _usings.Aliases)
        {
            if (alias.In == at && alias.Alias == name && _paths.Contains(alias.Target)
                && !(!_libraryCode && _libraryInternal.Contains(alias.Target)))
            {
                return alias.Target;
            }
        }

        string? found = null;

        foreach ((string In, string Namespace) import in _usings.Imports)
        {
            // Not a class library type the program cannot see (Binder.HiddenFromProgram).
            if (import.In != at || !HasPath(import.Namespace, name)
                || !_libraryCode && _libraryInternal.Contains(import.Namespace + "." + name))
            {
                continue;
            }

            if (found != null && found != import.Namespace + "." + name)
            {
                return null;
            }
            found = import.Namespace + "." + name;
        }

        return found;
    }

    private bool IsWord(TypeRef r)
    {
        if (r.ArrayRank > 0 || r.PointerDepth > 0)
        {
            return true;                        // an address, whatever it addresses
        }

        if (Narrow.Contains(r.Name) || ByValue(r.Name))
        {
            return false;
        }

        // A NUMBER THE SIZE OF A WORD IS STILL A NUMBER. The one compiled copy
        // treats its T as a reference -- `held + " "` reads the vtable and calls
        // ToString through it -- so nint, nuint, and long where the word is 64
        // bits, get copies of their own as int does. Sharing theirs with the
        // references ran a long's value as an object's address.
        if (r.Name is "nint" or "nuint" or "long" or "ulong")
        {
            return false;
        }

        if (r.Name is "string" or "object" or "dynamic" or CanonName || _byRef.Contains(r.Name))
        {
            return true;
        }

        // A SPECIALISATION IS WHAT ITS TEMPLATE IS, from the moment it is
        // claimed. Its declaration reaches _byRef only once it has been made,
        // so `List<List<int>>` shared the canonical copy in a unit that had
        // made List<int> first and was a copy of its own in one that had not
        // -- two descriptors of one name, which the link refused.
        return _claimedByRef.TryGetValue(r.Name, out bool reference) && reference;
    }

    /// <summary>Every specialisation claimed (Instantiate), and whether its template is a reference type.</summary>
    private readonly Dictionary<string, bool> _claimedByRef = new(StringComparer.Ordinal);

    private CompilationUnit Run(CompilationUnit unit)
    {
        // KEYED BY NAME AND ARITY, because `Func<T, TResult>` and `Func<T1, T2, TResult>` are
        // two types that share a name -- which is how .NET spells them, and
        // therefore how anything hoping to compile C# has to spell them too.
        //
        // Keyed by name alone, the second declaration replaced the first and
        // every use of the other arity was reported as taking the wrong number
        // of type arguments. The CLR does exactly this and calls them Func`2
        // and Func`3; the backtick is the only part not worth copying.
        // A PROGRAM'S TYPE AND THE LIBRARY'S OF ONE NAME, generic or not: the
        // library's keeps its name, in every compile -- a unit compiled
        // against the library's declarations then calls, lays out and shares
        // what the library's object defines -- and the program's moves aside
        // (MoveAside), where the program's own code finds it first (Path,
        // GenericPath) and the library's never does: `IEquatable<Index>`
        // written in the library's Index is its own Index's. Moved here,
        // before any path is known, so that every path is its moved one; and
        // remembered from the declarations each round, which a round's own
        // monomorphiser does not outlive.
        HashSet<string> libraries = new(unit.Types.Where(t => Binder.ClassLibrarySide(t) && t.Outer is null && t.Namespace.Length == 0)
            .Select(t => Arity(t.Name, t.TypeParams.Count)), StringComparer.Ordinal);
        foreach (TypeDecl t in unit.Types.Where(t => !Binder.ClassLibrarySide(t) && !t.MovedAside && t.Outer is null && t.Namespace.Length == 0).ToList())
        {
            if (libraries.Contains(Arity(t.Name, t.TypeParams.Count))) MoveAside(t);
        }
        foreach (TypeDecl t in unit.Types)
        {
            if (t.MovedAside && t.Outer == TypeDecl.ProgramHome) _movedAside.TryAdd(t.Name, TypeDecl.ProgramHome + "." + t.Name);
        }
        if (_movedAside.Count > 0)
        {
            foreach (TypeDecl t in unit.Types.Where(t => !Binder.ClassLibrarySide(t) && t.Outer is not null))
            {
                if (MovedPath(t.Outer!) is string outer) t.Outer = outer;
            }
        }

        foreach (TypeDecl t in unit.Types.Where(t => t.TypeParams.Count > 0))
        {
            string key = Arity(TemplatePath(t), t.TypeParams.Count);
            // A PROGRAM'S TEMPLATE AND THE LIBRARY'S OF ONE NAME, met here
            // still (one nested alike in both): the library's keeps the name
            // and the program's moves aside, as above.
            if (_generic.TryGetValue(key, out TypeDecl? other) && Binder.ClassLibrarySide(other) != Binder.ClassLibrarySide(t))
            {
                TypeDecl program = Binder.ClassLibrarySide(other) ? t : other;
                _generic[key] = Binder.ClassLibrarySide(other) ? other : t;
                MoveAside(program);
                continue;
            }
            _generic[key] = t;
        }

        // Which simple names are declared twice, for ImportedLater.
        HashSet<string> named = new(StringComparer.Ordinal);
        foreach (TypeDecl t in unit.Types)
        {
            if (!named.Add(t.Name)) _sharedNames.Add(t.Name);
        }

        // WHICH NAMES ARE A MACHINE WORD, gathered before anything is
        // instantiated, because whether one compiled copy can serve a type
        // argument is a question about that argument's SHAPE and the shape is
        // in its declaration.
        foreach (TypeDecl t in unit.Types)
        {
            // One string a path, whichever round spelt it: every round's
            // monomorphiser lives on in the lists it deferred, and each held
            // the unit's paths again, joined anew.
            string path = t.Outer is null ? t.Name : Interned.Name(t.Outer + "." + t.Name);

            AddPath(path);
            if (!Binder.ClassLibrarySide(t)) AddProgramScopes(path);
            if ((t.Outer is null || t.Outer == t.Namespace) && (t.Mods & Mods.Public) == 0 && Binder.ClassLibrarySide(t))
                _libraryInternal.Add(path);

            if (t.Outer is not null)
            {
                _soleNested[t.Name] = _soleNested.ContainsKey(t.Name) ? null : path;
            }

            // BOTH SPELLINGS, because a type argument may arrive either way:
            // qualified once it has been through Qualify, and simple in a
            // declaration that has not.
            if (t.Kind is TypeKind.Struct or TypeKind.Enum)
            {
                _byValue.Add(t.Name);
                _byValue.Add(path);
            }
            else
            {
                _byRef.Add(t.Name);
                _byRef.Add(path);
            }
        }

        // SPECIALISATIONS ALREADY IN THE UNIT ARE ALREADY MADE.
        //
        // This runs more than once now: a generic METHOD is specialised by the
        // checker, and the result has to go round again so the new bodies get
        // their own generic types instantiated. On the second pass `List$Node`
        // is sitting right there as an ordinary declaration, and remaking it
        // from the template is how it came to be declared twice.
        foreach (TypeDecl t in unit.Types.Where(t => t.Specialised))
        {
            _claimed.Add(t.Name);
            _made[t.Name] = t;
            if (t.Kind is TypeKind.Struct or TypeKind.Enum) _madeValue.Add(t.Name);
        }
        PlaceNeeds(unit);

        if (_generic.Count == 0 && _requireDeclaration is null)
        {
            return unit;
        }

        // A LIBRARY COMPILES THE CANONICAL COPY OF EVERY TEMPLATE IT OWNS,
        // whether or not it uses one itself.
        //
        // This is the copy every consumer links instead of cloning, so it has to
        // be there before any consumer asks -- and a library cannot know what
        // its consumers will instantiate. Compiling it unconditionally costs the
        // library the one copy that was going to exist somewhere anyway.
        if (_library)
        {
            foreach (TypeDecl t in unit.Types.Where(t => t.TypeParams.Count > 0 && !t.External && !t.Elsewhere && Shareable(t)))
            {
                Canonicalise(t);
            }
        }

        // AND A CONSUMER NAMES EVERY CANONICAL COPY ITS LIBRARIES OWN.
        //
        // A library's header declares the signatures a consumer compiles
        // against, and a generic method's parameter has already been erased to
        // the canonical copy by the time it is written -- `string.Join` takes a
        // `List$__canon`. So the consumer must be able to resolve that name
        // even when it never instantiates a list of its own, or the header it
        // was handed refers to a type it was not told about.
        //
        // External, so this declares the name and imports the code; it does not
        // compile a second copy of anything.
        foreach (TypeDecl t in unit.Types.Where(t => t.TypeParams.Count > 0 && t.External && Shareable(t)))
        {
            Canonicalise(t);
        }

        CompilationUnit output = new() { Line = unit.Line, Col = unit.Col, UsesDynamic = unit.UsesDynamic };
        output.Usings.AddRange(unit.Usings);
        output.TupleNamings.AddRange(unit.TupleNamings);
        output.RegistrySchemas.AddRange(unit.RegistrySchemas);

        // Expansion builds a NEW unit rather than editing this one in place,
        // and the binder that reads warnings out of it -- the only reader of
        // Pragmas -- only ever sees the expanded copy. Left behind here, a
        // `#pragma warning disable` would parse correctly and then silence
        // nothing.
        output.Pragmas.AddRange(unit.Pragmas);

        foreach ((string path, string key) in unit.RegistryKeys)
        {
            output.RegistryKeys[path] = key;
        }

        // Concrete declarations pass through, with their bodies rewritten so
        // any generic reference inside them names a specialisation.
        Metadata.DeclarationBatch required = new();
        _rewritingUnit = true;
        foreach (TypeDecl t in unit.Types.Where(t => t.TypeParams.Count == 0))
        {
            try { output.Types.Add(RewriteDecl(t, new Dictionary<string, TypeRef>(StringComparer.Ordinal), t.Name)); }
            catch (Metadata.DeclarationDemand demand) { required.Add(demand); }
        }
        _rewritingUnit = false;
        foreach (string key in _templateBatch.Keys) required.Add(new Metadata.DeclarationDemand(key));
        required.ThrowIfAny();

        // AND THE TEMPLATES SURVIVE, unrewritten and uncompiled.
        //
        // Not to be emitted -- the binder gives them no layout, no type bit and
        // no vtable slots, and the code generator skips them -- but to be
        // NAMED. A generic method declared over `List<T>` has a parameter that
        // is a list of something not yet decided, and the checker cannot look
        // at it at all unless `List` is a type it knows.
        //
        // Dropping them is why a method's own type argument had to be erased to
        // the machine word, and that erasure is what killed the element type at
        // the call.
        foreach (TypeDecl t in unit.Types.Where(t => t.TypeParams.Count > 0))
        {
            output.Types.Add(t);
        }

        // Specialising can discover further instantiations — a Box<int> whose
        // body mentions Pair<int,int> — so this drains rather than iterating.
        while (_pending.Count > 0)
        {
            Job job = _pending.Dequeue();

            Dictionary<string, TypeRef> map = JobMap(job.Template, job.Args);

            // A WORD-SHAPED COPY TAKES NO BODIES. Canon names the one copy
            // whose instructions serve it, the checker skips its bodies and
            // the lowering emits none (Binder.CheckBodies), so a copied body
            // was a whole method's tree held for nothing -- and the walk over
            // it queued the instantiations that body would have needed, which
            // the canonical body already asks for over the machine word.
            // Across a compiler's worth of List, Dictionary and HashSet over
            // reference types that was most of the declarations in memory.
            _bodiesElsewhere = job.Canon != null;
            // THE SHARED COPY OF A CLASS reads what its type arguments are from
            // the object it runs for (ICanonSlot). Known by its name: it is
            // queued by Canonicalise, or by a use written over __canon.
            // A STRUCT'S, from the context its members are handed (Binder.
            // StructContext): a struct value has no header to read one from.
            _canonParams = job.Template.Kind is TypeKind.Class or TypeKind.Struct && job.Canon is null
                && job.Name == CanonNameOf(TemplatePath(job.Template), job.Template.TypeParams.Count) ? CanonParams(job.Template) : null;
            _canonMade = _canonParams is null ? null : new List<TypeRef>();
            _canonLambdas = 0;
            TypeDecl made;
            // ITS BODIES ARE THIS UNIT'S NOW, word-shaped copy or not: the
            // receipt then depends on the template's text (TypeDecl.BodiesUsed).
            job.Template.BodiesCopied();
            try
            {
                made = RewriteDecl(job.Template, map, job.Name);
            }
            finally
            {
                _bodiesElsewhere = false;
                _canonParams = null;
            }

            // WHERE ITS CODE LIVES, which is the whole of code sharing.
            //
            // The declaration is complete either way -- every field, every
            // signature -- because that is what checks the caller and lays
            // out the object. Canon says only that the INSTRUCTIONS are
            // somewhere else, and External says that somewhere else is
            // another image.
            made.External = job.External;
            made.Canon = job.Canon;
            made.Specialised = true;
            // Specializations have globally unique generated names. Keep the
            // original namespace/using scope for checking their bodies, but
            // do not prefix the generated key with the namespace a second time.
            made.Outer = null;

            // WHAT IT WAS MADE FROM, so the checker can find its way back:
            // `List$Node` is `List` applied to `Node`, and a generic method
            // declared over `List<T>` works out that T is Node by asking.
            made.Template = TemplatePath(job.Template);
            made.WritableTemplateArgs.AddRange(job.Args);
            made.TemplateParams = job.Template.TypeParams;

            // WHAT ITS SHARED CODE MAKES, for this copy's arguments (TypeDecl.CanonMade):
            // the canonical copy's list, made before any copy sharing it.
            if (_canonMade is not null)
            {
                made.CanonMadeWritten = _canonMade;
                _canonMadeOf[job.Name] = _canonMade;
            }
            List<TypeRef>? written = _canonMade
                ?? (job.Canon is not null && job.Template.Kind is TypeKind.Class or TypeKind.Struct
                    ? _canonMadeOf.GetValueOrDefault(job.Canon) ?? _made.GetValueOrDefault(job.Canon)?.CanonMadeWritten
                    : null);
            if (written is { Count: > 0 })
            {
                made.CanonMade = new List<TypeRef>(written.Count);
                foreach (TypeRef w in written) made.CanonMade.Add(Sub(w, map));
            }
            _canonMade = null;

            if (job.External)
            {
                made.LibSlot = job.Template.LibSlot;
            }

            // ITS MEMBERS WAIT TO BE ASKED FOR, when nothing can need them
            // unasked (MembersLater). They were made all the same, just now,
            // and are dropped: the rewrite of their signatures is what
            // queued the specialisations they name, so the set of types this
            // unit declares is the one it always was. What is deferred is
            // only the copies of the members themselves, which the binder
            // asks for on first use (MakeMembers).
            //
            // A COPY MADE PER ARGUMENT TOO, bodies and all (BodiesLater):
            // List<int> carries every method of List rewritten, and a unit
            // that only names one in a signature it never calls pays for
            // all of them. The rewrite just done was the whole of it, bodies
            // included, so what the bodies name is queued as it always was.
            bool bodies = BodiesLater(job);
            if ((job.Canon is not null || bodies) && MembersLater(job.Template))
            {
                TypeDecl template = job.Template;
                List<TypeRef> args = job.Args;
                string name = job.Name;
                // Where its names were read from, as they were read: a later
                // round may move the template itself (MoveAside).
                // And its members as they are now: binding adds to a template's
                // own list (Binder.Initialisers, an implied constructor), and
                // a copy is made of the list this rewrite read, as any copy
                // made in this round was. One list a template, a round.
                (string, string, FileScope?, bool) scope = ScopeOf(template);
                if (!_templateMembers.TryGetValue(template, out List<MemberDecl>? read))
                {
                    read = new List<MemberDecl>(template.Members);
                    _templateMembers[template] = read;
                }
                List<MemberDecl> members = read;
                if (!_templateNames.TryGetValue(template, out HashSet<string>? names))
                {
                    names = MemberNames(read);
                    _templateNames[template] = names;
                }
                made.DeferMembers(asking => MakeMembers(template, members, args, name, scope, bodies ? asking : null), names);
                System.Threading.Interlocked.Increment(ref Corsac.UnitScope.Current.DeferredSpecialisations);
                if (bodies) System.Threading.Interlocked.Increment(ref Corsac.UnitScope.Current.DeferredWithBodies);
            }
            else
            {
                System.Threading.Interlocked.Add(ref Corsac.UnitScope.Current.SpecialisedMembers, made.Members.Count);
            }

            _made[job.Name] = made;
            if (made.Kind is TypeKind.Struct or TypeKind.Enum) _madeValue.Add(job.Name);
            output.Types.Add(made);
            System.Threading.Interlocked.Increment(ref Corsac.UnitScope.Current.Specialisations);
        }
        // AND AGAIN AFTER THE SPECIALISATIONS. Rewriting the queue above names
        // templates too -- EqualityComparer`1 reached only from a specialised
        // body -- and anything recorded there is found after the earlier
        // check has already run. Left unraised it becomes a name the binder
        // reports as undeclared instead of one more round that loads it.
        _templateBatch.ThrowIfAny();
        output.TupleNamings.AddRange(_tupleNamings);

        // WHAT A DEFERRED MEMBER LIST CANNOT NEED IS LET GO, because this
        // monomorphiser lives on in every list it deferred. The declarations
        // made here belong to the unit returned; the type arguments settled
        // and the tuple namings found were for the rewrite just finished and
        // are recorded again by any rewrite that follows (MakeMembers).
        // THE ROOM THEY TOOK GOES WITH THEM: emptied, a table keeps the
        // buckets it grew to, and the settled references and the queue of a
        // compiler unit's expansion were a megabyte and more of empty slots
        // held through every later round by the lists this one deferred.
        _made.Clear();
        _made.TrimExcess();
        _settled.Clear();
        _settled.TrimExcess();
        _tupleNamings.Clear();
        _tupleNamings.TrimExcess();
        _sharedNames.Clear();
        _sharedNames.TrimExcess();
        _pending.TrimExcess();
        // AND WHAT IS ONLY REMEMBERED TO SAVE ASKING AGAIN: the names found
        // not to be templates in a scope, the scopes' parents, and the arrays
        // whose sequences were instantiated where they were read. Asked again
        // by a deferred list, each is answered as it was -- a name absent is
        // one already demanded (Candidate), a sequence one already claimed
        // (Instantiate) -- and kept, they were a megabyte of keys spelt for
        // this round held through every later one. Now that interfaces wait
        // to be asked for too, nearly every round leaves a list deferred.
        _absent.Clear();
        _absent.TrimExcess();
        _absentAt = -1;
        _parents.Clear();
        _parents.TrimExcess();
        _sequencesSeen.Clear();
        _sequencesSeen.TrimExcess();
        _sequencesSeenUnscoped.Clear();
        _sequencesSeenUnscoped.TrimExcess();
        return output;
    }

    /// <summary>
    /// A specialisation's map of type parameter to argument, with the state
    /// a rewrite of its template reads set for it: the arguments as spelt
    /// where they were written, and what each parameter is constrained to.
    /// </summary>
    private Dictionary<string, TypeRef> JobMap(TypeDecl template, List<TypeRef> args)
    {
        Dictionary<string, TypeRef> map = new(StringComparer.Ordinal);

        _structParams.Clear();
        _paramInfo.Clear();
        for (int i = 0; i < template.TypeParams.Count && i < args.Count; i++)
        {
            Settled(args[i]);
            map[template.TypeParams[i].Name] = args[i];
            _paramInfo[template.TypeParams[i].Name] = template.TypeParams[i];
            if (template.TypeParams[i].Struct) _structParams.Add(template.TypeParams[i].Name);
        }
        return map;
    }

    /// <summary>
    /// WHETHER A WORD-SHAPED COPY OF THIS TEMPLATE MAY HAVE ITS MEMBERS MADE
    /// ON FIRST USE (TypeDecl.DeferMembers, TypeSymbol.DeclareMembersLater).
    /// A copy made per argument asks this too, and BodiesLater besides.
    ///
    /// The copy's code is the canonical copy's and is never checked or
    /// emitted here (Binder.CheckBodies, Lowering.Emits), so its members are
    /// declarations only, and a declaration nobody asks about changes
    /// nothing. Everything that does ask -- a lookup, a conversion operator,
    /// layout, slots, a descriptor -- comes through TypeSymbol, which declares
    /// them first. What is left out is what something can need WITHOUT
    /// asking, by walking every type:
    ///
    /// A CLASS OR A STRUCT. A struct's size, alignment and whether it is
    /// held in line are read off its symbol wherever one is held by value,
    /// and each of those reads declares and lays it out first
    /// (TypeSymbol.InstanceSize, InlineAlign, HeldInline, InlineDecided).
    /// Not an enum, which has no members to speak of.
    ///
    /// OR AN INTERFACE, whose methods are counted for the slot numbering of
    /// every family: they are counted as its template's, which every copy
    /// has in the same order, from a copy that was declared (Binder.Run),
    /// and one declared after the numbering takes its family's slots
    /// (Binder.InterfaceSlotsLater). Not one whose members carry a slot an
    /// imported template chose (VtableSlotHint), which the numbering reserves
    /// before it counts anything.
    ///
    /// NOT A DELEGATE, which is an interface here and is numbered as one;
    /// its one or two members are too few to be worth a doubt.
    ///
    /// NO EXTENSION METHOD in it, because extension lookup walks every type
    /// of a namespace (Binder.Extension) and passes over the deferred ones.
    /// C# allows none in a generic class anyway (CS1106).
    ///
    /// No static state either, but a word-shaped copy never has any: a
    /// template with some is copied per argument (Shareable), so nothing of
    /// this kind is laid out, initialised or numbered in a static order --
    /// and a copy per argument with some is not deferred (BodiesLater).
    /// </summary>
    private static bool MembersLater(TypeDecl template)
        => template.Kind is TypeKind.Class or TypeKind.Struct or TypeKind.Interface && !template.IsDelegate
        && !template.Members.Any(m => m is MethodDecl { Params.Count: > 0 } method && method.Params[0].IsThis
            || m.VtableSlotHint >= 0);

    /// <summary>
    /// WHETHER A COPY MADE PER ARGUMENT MAY HAVE ITS MEMBERS AND THEIR BODIES
    /// MADE ON FIRST USE -- List&lt;int&gt;, List&lt;(A, B)&gt;, Dictionary&lt;long,
    /// Foo&gt; -- as a word-shaped copy's are (MembersLater says which kinds).
    /// These bodies are this copy's own: when the members are made the
    /// binder checks them with the rest of the bodies it is checking, and
    /// lowering emits what reaches them (Binder.DeclareMembersNow).
    ///
    /// NOT THE CANONICAL COPY, which records what its bodies make as they
    /// are copied (CanonMadeWritten), and which every word-shaped copy's
    /// code is. NOT ONE WITH STATIC STATE, which is initialised in an order
    /// set over every type (Binder.StaticInitialisers). NOT AN EXTERNAL ONE,
    /// whose code is another image's. And NOT IN A WHOLE LIBRARY, which
    /// publishes every method of every type it holds (Lowering.Run), asked
    /// for or not.
    ///
    /// A PART OF ONE DEFERS THEM LIKE A PROGRAM. Every unit of a project but
    /// its entry is compiled as a library, and one of several roots no copy:
    /// an instantiation belongs to whoever wanted it, and is reached from
    /// that one's code (Lowering.PartOfALibrary). So a copy nothing in the
    /// unit asks for has no code here either way, and its code and the
    /// records that describe code are what they were. What such a unit no
    /// longer writes is what came of checking bodies it never emitted:
    ///
    /// THEIR INTERRUPT FACTS (Lto.InterruptNotes). The link follows only the
    /// calls a handler's chain names, and each is a call from a body checked
    /// in the unit that makes it, to a method whose copy that unit asked for
    /// and so checked too (Binder.DeclareMembersNow): the fact the link
    /// follows is that unit's own. A fact is named for its copy, arguments
    /// and all, so the one a unit drops is the very fact any other unit
    /// holding the copy writes. The rest are in the order checked, the
    /// copies asked for after the others.
    ///
    /// THE LAYOUT RECORDS OF TYPES ONLY THOSE BODIES USED (ManagedLayouts):
    /// the records follow use, a type's own unit always describes it, and
    /// the link only compares what two units both describe -- an opinion
    /// about a type no code of this unit's touches had nothing to check.
    ///
    /// And the lookups those bodies made, from the dependency receipt.
    /// </summary>
    private bool BodiesLater(Job job)
        => job.Canon is null && !job.External && (!_library || Corsac.Lang.Lower.Lowering.PartOfALibrary) && !HasStaticState(job.Template)
        && job.Name != CanonNameOf(TemplatePath(job.Template), job.Template.TypeParams.Count);

    /// <summary>
    /// EVERY NAME A COPY OF THESE MEMBERS IS DECLARED UNDER (Binder.
    /// DeclareMembersIn), read off the template's list: a copy keeps each
    /// member's name, its constructors apart, which are named for the copy.
    /// A field by its name; a property by its backing field and both its
    /// accessors, whether or not it has them; a method by its name, and an
    /// explicit implementation by the member it implements as well, which is
    /// what the matching of an override or a slot compares. MORE THAN IT HAS
    /// IS HARMLESS -- a name here only means the type is declared to look --
    /// and what is not here must be nothing it can have. What binding adds
    /// when it declares the copy, a constructor and initialiser helpers, and
    /// a generic method's copies, are spelt with the type's name or a `$`,
    /// and TypeSymbol.MayHave never answers no to either.
    /// </summary>
    internal static HashSet<string> MemberNames(List<MemberDecl> members)
    {
        HashSet<string> names = new(StringComparer.Ordinal);
        foreach (MemberDecl m in members)
        {
            switch (m)
            {
                case FieldDecl f:
                    names.Add(f.Name);
                    break;
                case PropertyDecl p:
                    names.Add("<" + p.Name + ">");
                    names.Add(NameTable.Accessor("get_", p.Name));
                    names.Add(NameTable.Accessor("set_", p.Name));
                    break;
                default:
                    names.Add(m.Name);
                    break;
            }
        }
        return names;
    }

    /// <summary>
    /// A deferred specialisation's members, made now: the rewrite its job
    /// made and dropped (Run), again. THE SAME MONOMORPHISER IN THE SAME
    /// STATE, so the same copies come out: the tables a rewrite spells a
    /// name from were filled before the first job (the paths, the words, the
    /// templates, the moves to System), a specialisation is claimed before
    /// any name is spelt with it, the template's members and where it was
    /// written are the ones that rewrite read (Run keeps them), every
    /// specialisation the members name was claimed by that first rewrite,
    /// and every declaration it wanted was asked of the index then. Anything
    /// new queued, demanded or reported here would mean that no longer
    /// holds, which is a fault in the compiler and is said so rather than
    /// compiled past.
    ///
    /// <paramref name="bodies"/> is the declaration asking, when the copy is
    /// one made per argument and its bodies are made with its members. A
    /// TEMPLATE'S INITIALISERS MAY HAVE BEEN PLACED SINCE its members were
    /// read: binding puts them into the template's own constructors, in
    /// place, and gives it the constructor and the methods they need
    /// (Binder.Initialisers). A copy made then is made as a later round
    /// makes one -- from the template's members as they are now, with its
    /// initialisers already placed -- or the constructors read would carry
    /// them once and the copy's own placing a second time, calling methods
    /// the list read never had.
    /// </summary>
    private List<MemberDecl> MakeMembers(TypeDecl template, List<MemberDecl> members, List<TypeRef> args, string name,
                                         (string Scope, string Namespace, FileScope? Usings, bool Library) scope,
                                         TypeDecl? bodies)
    {
        int errors = _errors.Count;
        bool demanded = _templateBatch.Any;
        if (bodies is not null && template.InitialisersPlaced && !bodies.InitialisersPlaced)
        {
            members = template.Members;
            bodies.InitialisersPlaced = true;
        }
        List<MemberDecl> made = new(members.Count);

        Dictionary<string, TypeRef> map = JobMap(template, args);
        _bodiesElsewhere = bodies is null;
        _canonParams = null;
        _canonMade = null;
        (string, string, FileScope?, bool) was = (_scope, _inNamespace, _usings, _libraryCode);
        LeaveScope(scope);
        try
        {
            RewriteMembers(template, members, map, name, made);
        }
        finally
        {
            LeaveScope(was);
            _bodiesElsewhere = false;
            _settled.Clear();
            _tupleNamings.Clear();
        }

        if (_pending.Count > 0 || _errors.Count != errors || _templateBatch.Any != demanded)
        {
            throw new InvalidOperationException(
                $"the members of '{name}', made when first asked for, named a type, a declaration or a mistake "
                + "their first making did not: deferred members must be made exactly as they were");
        }
        System.Threading.Interlocked.Add(ref Corsac.UnitScope.Current.MembersMadeLater, made.Count);
        return made;
    }

    /// <summary>
    /// Whether a template can have the shared word-shaped copy at all: not
    /// when a parameter is `where T : struct`, which no machine word can be
    /// -- that copy made its `T?` an `object?` with no HasValue, and a unit
    /// owning `Box<T> where T : struct` could not compile.
    ///
    /// NOR WHEN ONE IS `new()` (or `unmanaged`), or constructed by
    /// Activator.CreateInstance (TypeParam.Made): `new T()` in a copy of its
    /// own is `new` of what T is, a constructor called directly and known
    /// to every analysis, where a shared copy would have to find one at run
    /// time through a word every type's descriptor carried -- every public
    /// parameterless constructor in the program kept for it. A generic
    /// METHOD is copied per argument already; shared code cannot hand a
    /// `new()` parameter a word, its own parameter being `new()` too.
    ///
    /// NOR WHEN ONE IS CONSTRAINED TO A TYPE (`where T : IEntity`): the shared
    /// copy stood such a T on its constraint, so what its code asked of T at
    /// run time it asked of the constraint -- `OfType<T>()` kept every
    /// IEntity, a `(T)x` passed any IEntity, and a Repo<Customer> handed an
    /// Order back as a Customer. A copy per argument knows its T.
    /// </summary>
    private static bool Shareable(TypeDecl template)
        => !template.TypeParams.Any(p => p.Struct || p.New || p.Unmanaged || p.Made || p.Constraints.Count > 0) && !HasStaticState(template);

    /// <summary>
    /// A GENERIC TYPE'S STATICS ARE EACH INSTANTIATION'S OWN in C#: EmptyArray
    /// of string and of Exception hold two arrays, each of its own element
    /// type. One copy shared by every reference argument held one static for
    /// all of them, made with the shared element type: Array.Empty of string
    /// was no string[], and the compiler built natively, asking that of an
    /// empty target list, took a call that reaches nothing for an escape the
    /// managed build did not see. A type with static storage -- a static
    /// field, a static auto property, a static constructor -- is copied per
    /// argument. A const is no storage.
    /// </summary>
    private static bool HasStaticState(TypeDecl template)
        => template.Members.Any(m => m switch
        {
            FieldDecl f => f.Mods.HasFlag(Mods.Static) && !f.Mods.HasFlag(Mods.Const),
            PropertyDecl p => p.Mods.HasFlag(Mods.Static) && p.Auto,
            MethodDecl c => c.IsCtor && c.Mods.HasFlag(Mods.Static),
            _ => false,
        });

    /// <summary>
    /// Queues the canonical copy of a template and answers what it is called.
    ///
    /// Every type parameter becomes <c>__canon</c>, which is a machine word, so
    /// the result is the one compiled copy that serves every word-shaped set of
    /// arguments this template will ever be given.
    /// </summary>
    private string Canonicalise(TypeDecl template)
    {
        List<TypeRef> canonArgs = template.TypeParams
            .Select(p => new TypeRef { Name = CanonName, Line = template.Line, Col = template.Col })
            .ToList();

        string name = MangledName(TemplatePath(template), canonArgs);

        if (_claimed.Add(name))
        {
            // A WORD FROM THE MOMENT IT IS CLAIMED, as Instantiate's claim is
            // (IsWord): claimed here first, `Wrap<__canon>` was no word to a
            // later `Holder<Wrap<__canon>>` -- a copy of its own in a unit
            // that met Wrap<string> first and the canonical copy's sharer in
            // one that met Wrap<__canon> first.
            _claimedByRef[name] = template.Kind is not (TypeKind.Struct or TypeKind.Enum);

            // NO CONSTRAINED PARAMETER REACHES THIS COPY: a template with one
            // is copied per argument (Shareable), where `x.Area()` over a T
            // constrained to IShape is a call on what T is. Stood on its
            // constraint here, T answered as the constraint at run time.
            // EACH __canon KNOWS WHICH PARAMETER IT IS (TypeRef.CanonIndex),
            // so that a generic method called with it is handed the argument
            // the object's type context holds (Monomorphiser.CopyName).
            List<TypeRef> bodyArgs = template.TypeParams
                .Select((p, i) => new TypeRef { Name = CanonName, CanonIndex = i, Line = template.Line, Col = template.Col })
                .ToList();

            // External when it came from a library: the code is in that
            // library's image and this compilation only needs to be able to
            // name it. Ours when we are the library building it.
            _pending.Enqueue(new Job(template, bodyArgs, name, template.External, null));
        }
        return name;
    }

    /// <summary>The type parameters of the template being copied, by name: what each is constrained to (`new()`).</summary>
    private readonly Dictionary<string, TypeParam> _paramInfo = new(StringComparer.Ordinal);

    /// <summary>The same, for the type parameters of the generic method being copied (_methodParams).</summary>
    private readonly Dictionary<string, TypeParam> _methodParamInfo = new(StringComparer.Ordinal);

    /// <summary>Where `new T()` has been refused already: a template is copied once per argument, and said once.</summary>
    private readonly HashSet<(int Line, int Col)> _refusedNew = new();

    /// <summary>
    /// `new T()`, T A TYPE PARAMETER of the template or the method being
    /// copied (C# 12.8.17.2). Refused without `new()`, `struct` or
    /// `unmanaged` on T (CS0304), and with arguments (CS0417). Over a
    /// type argument the copy knows, it is `new` of that type, as written,
    /// with the parameter put in, which is the substitution every `new`
    /// gets. Over one only run time knows -- a shared method copy's
    /// (TypeRef.CanonIndex), or the machine word itself -- it is refused:
    /// the copies are arranged so that never happens. The `new` is
    /// rewritten as any other.
    /// </summary>
    private void ParameterMade(NewExpr nw, Dictionary<string, TypeRef> map)
    {
        TypeRef written = nw.Type;
        if (nw.ArraySize is not null || nw.Elements is not null || nw.Utf8Bytes is not null || nw.Collection
            || written.Name.Length == 0 || written.Args.Count != 0 || written.ArrayRank != 0 || written.PointerDepth != 0)
        {
            return;
        }
        bool classParam = map.ContainsKey(written.Name) && _paramInfo.ContainsKey(written.Name);
        TypeParam? param = classParam ? _paramInfo[written.Name]
                         : _methodParams.Contains(written.Name) ? _methodParamInfo.GetValueOrDefault(written.Name) : null;
        if (param is null)
        {
            return;
        }
        if (!param.Constructible)
        {
            if (_refusedNew.Add((nw.Line, nw.Col)))
            {
                _errors.Add(new CompileError(_file, nw.Line, nw.Col,
                    $"CS0304: Cannot create an instance of the variable type '{written.Name}' because it does not have the new() constraint"));
            }
            return;
        }
        if (nw.Args.Count != 0)
        {
            if (_refusedNew.Add((nw.Line, nw.Col)))
            {
                _errors.Add(new CompileError(_file, nw.Line, nw.Col,
                    $"CS0417: '{written.Name}': cannot provide arguments when creating an instance of a variable type"));
            }
            return;
        }
        // A method's own parameter in its template, not yet bound: its copy decides.
        if (!map.TryGetValue(written.Name, out TypeRef? bound) || !nw.Body.IsEmpty)
        {
            return;
        }
        if (bound.Name != CanonName && bound.CanonIndex == -1)
        {
            return;
        }
        // NEVER A WORD: a class constructing its parameter is copied per
        // argument (Shareable), and a method's copy is made per argument
        // unless shared code hands it one only run time knows -- which a
        // parameter that is not `new()` itself cannot be handed (CS0310).
        if (_refusedNew.Add((nw.Line, nw.Col)))
        {
            _errors.Add(new CompileError(_file, nw.Line, nw.Col,
                $"'new {written.Name}()' over a type argument only run time knows: give the parameter it comes from the new() constraint"));
        }
        return;
    }

    /// <summary>The type parameters of the canonical class copy being made, by name: their places (ICanonSlot).</summary>
    private Dictionary<string, int>? _canonParams;

    /// <summary>Whether the member being copied has a `this` to read them through.</summary>
    private bool _canonSelf;

    /// <summary>Whether the member being copied has been marked to (MemberDecl.ReadsTypeArguments).</summary>
    private bool _canonMarked;

    /// <summary>The canonical copy being made: the generic classes its instance code makes over its parameters (TypeDecl.CanonMadeWritten).</summary>
    private List<TypeRef>? _canonMade;

    /// <summary>Each canonical copy's list, by its name, for the copies that share it.</summary>
    private readonly Dictionary<string, List<TypeRef>> _canonMadeOf = new(StringComparer.Ordinal);

    /// <summary>
    /// `new X&lt;T&gt;(...)` in the canonical copy's instance code, X a class
    /// that shares a canonical copy of its own and every argument one of this
    /// copy's parameters: marked to take its descriptor from the object's
    /// type context, after the parameters' own entries (ICanonSlot).
    /// </summary>
    private NewExpr CanonMadeObject(NewExpr made, NewExpr source, Dictionary<string, TypeRef> map)
    {
        if (source.CanonSlot >= 0)
        {
            made.CanonSlot = source.CanonSlot;
            made.CanonSelf = new ThisExpr { Context = true, Line = made.Line, Col = made.Col };
            _canonMarked = true;
            return made;
        }
        if (CanonClassEntry(source.Type, source, map) is not int slot) return made;
        made.CanonSlot = slot;
        made.CanonSelf = new ThisExpr { Context = true, Line = made.Line, Col = made.Col };
        _canonMarked = true;
        return made;
    }

    /// <summary>
    /// The entry of this copy's type context for a class it makes over its
    /// parameters (CanonMadeObject, CanonTask), or null where it has none:
    /// a class sharing a canonical copy, every argument a word.
    /// </summary>
    private int? CanonClassEntry(TypeRef written, Node source, Dictionary<string, TypeRef> map)
    {
        if (!_canonSelf || _canonParams is null || _canonMade is null || written.Args.Count == 0
            || written.ArrayRank != 0 || written.PointerDepth != 0 || !OverCanonParams(written))
        {
            return null;
        }
        string name = GenericPath(written.Name, written.Args.Count, source) ?? Path(written.Name);
        if (!_generic.TryGetValue(Arity(name, written.Args.Count), out TypeDecl? template)
            || template.Kind != TypeKind.Class || !Shareable(template) || template.TypeParams.Any(p => p.Struct))
        {
            return null;
        }
        // EVERY ARGUMENT A WORD, as this copy names it -- a parameter, an
        // array, a class made over one (`Holder<Wrap<T>>`): then the type made
        // shares the canonical copy for every argument this copy serves, and
        // the object is that copy's in every way but its descriptor. One over
        // a struct (`Holder<KeyValuePair<T, int>>`) is a copy of its own and
        // stays the copy this code names.
        foreach (TypeRef a in written.Args)
        {
            if (a.Args.Count == 0 && a.ArrayRank == 0 && _canonParams.ContainsKey(a.Name)) continue;
            if (!IsWord(Sub(a, map))) return null;
        }
        string key = EntryKey(written);
        int at = _canonMade.FindIndex(t => EntryKey(t) == key);
        if (at < 0)
        {
            at = _canonMade.Count;
            _canonMade.Add(written);
        }
        return 2 * _canonParams.Count + at;
    }

    /// <summary>
    /// AN ASYNC METHOD OF THE CANONICAL COPY'S INSTANCE CODE makes its
    /// Task&lt;X&gt; over its parameters (a ValueTask&lt;X&gt;'s too, when it
    /// boxes): its class entry, which the kickoff stamps the task with
    /// (MethodDecl.CanonTaskSlot). Over object it was a Task&lt;object&gt;,
    /// which a List of Task&lt;string&gt; refused.
    /// </summary>
    private void CanonTask(MethodDecl made, MethodDecl source, Dictionary<string, TypeRef> map)
    {
        if (made.CanonTaskSlot >= 0 || !source.Mods.HasFlag(Mods.Async) || source.Mods.HasFlag(Mods.Static) || source.Body is null
            || source.Returns is not { Args.Count: 1, ArrayRank: 0, PointerDepth: 0 } returns) return;
        string bare = returns.Name.Contains('.') ? returns.Name[(returns.Name.LastIndexOf('.') + 1)..] : returns.Name;
        if (bare is not ("Task" or "ValueTask")) return;
        TypeRef task = new() { Name = "Task", Arguments = returns.Args.ToList(), Line = returns.Line, Col = returns.Col };
        if (CanonClassEntry(task, source, map) is int slot)
        {
            made.CanonTaskSlot = slot;
            _canonMarked = true;
        }
    }

    /// <summary>
    /// AN ITERATOR OF THE CANONICAL COPY'S CODE makes a machine over its
    /// parameters: one entry of the type context, its face as written and
    /// marked as this method's (TypeRef.MadeFor), which each sharing
    /// instantiation's table fills with a variant of the machine listing
    /// that instantiation's faces (Lowering.MachineVariant). Over object it
    /// was an IEnumerable&lt;object&gt; for every List of strings.
    /// </summary>
    private void CanonMachine(MethodDecl made, MethodDecl source)
    {
        if (made.CanonMachineSlot >= 0 || !_canonSelf || _canonParams is null || _canonMade is null
            || source.Body is not { Iterator: true } || source.Returns is not { Args.Count: > 0, ArrayRank: 0, PointerDepth: 0 } face
            || !OverCanonParams(face)) return;
        TypeRef entry = new()
        {
            Name = face.Name, Arguments = face.Args.ToList(), Line = face.Line, Col = face.Col,
            MadeFor = "iter:" + source.Name + "(" + string.Join(",", source.Params.Select(p => p.Type.ToString())) + ")",
        };
        string key = EntryKey(entry);
        int at = _canonMade.FindIndex(t => EntryKey(t) == key);
        if (at < 0)
        {
            at = _canonMade.Count;
            _canonMade.Add(entry);
        }
        made.CanonMachineSlot = 2 * _canonParams.Count + at;
        _canonMarked = true;
    }

    /// <summary>
    /// A STATIC MEMBER OF ANOTHER SHARED CLASS CALLED OVER THIS COPY'S
    /// PARAMETERS -- `Maker<T>.Make()` in Shelf<T> -- handed that
    /// instantiation's context (Binder.ContextStatic): an entry of this
    /// copy's type context, marked so (TypeRef.MadeFor) that each sharing
    /// instantiation's table holds its token there (Lowering.TypeContext).
    /// </summary>
    private void CanonContextCall(CallExpr made, CallExpr source)
    {
        if (source.ContextSlot >= 0)
        {
            made.ContextSlot = source.ContextSlot;
            _canonMarked = true;
            return;
        }
        if (source.ContextNeed >= 0)
        {
            made.ContextNeed = source.ContextNeed;
            return;
        }
        // FROM A SHARED METHOD COPY, over its own type parameters only run
        // time knows: an entry of its dictionary (Need), the token its caller
        // finds for what they are.
        if (_needs is not null && source.Target is MemberExpr { Target: NameExpr { TypeArgs.Count: > 0 } called })
        {
            // No template table here (Specialise): whether the class shares
            // its code is the lowering's to ask, which hands the entry only to
            // a static that takes a context (ContextStatic).
            TypeRef asked = new() { Name = called.Name, Arguments = called.TypeArgs.ToList(), Line = called.Line, Col = called.Col, MadeFor = "context" };
            if (Need(asked, array: false) is int slot and >= 0) made.ContextNeed = slot;
            return;
        }
        if (!_canonSelf || _canonParams is null || _canonMade is null
            || source.Target is not MemberExpr { Target: NameExpr { TypeArgs.Count: > 0 } named }) return;
        TypeRef written = new() { Name = named.Name, Arguments = named.TypeArgs.ToList(), Line = named.Line, Col = named.Col };
        if (!OverCanonParams(written)) return;
        string name = GenericPath(written.Name, written.Args.Count, source) ?? Path(written.Name);
        if (!_generic.TryGetValue(Arity(name, written.Args.Count), out TypeDecl? template)
            || template.Kind != TypeKind.Class || !Shareable(template) || template.TypeParams.Any(p => p.Struct)) return;
        foreach (TypeRef a in written.Args)
        {
            if (a.Args.Count == 0 && a.ArrayRank == 0 && _canonParams.ContainsKey(a.Name)) continue;
            return;
        }
        written.MadeFor = "context";
        string key = EntryKey(written);
        int at = _canonMade.FindIndex(t => EntryKey(t) == key);
        if (at < 0)
        {
            at = _canonMade.Count;
            _canonMade.Add(written);
        }
        made.ContextSlot = 2 * _canonParams.Count + at;
        made.CanonSelf ??= new ThisExpr { Context = true, Line = made.Line, Col = made.Col };
        _canonMarked = true;
    }

    /// <summary>
    /// A STATIC FIELD OF A GENERIC TYPE COPIED PER ARGUMENT (HasStaticState),
    /// READ IN SHARED CODE OVER WHAT ONLY RUN TIME KNOWS -- `EmptyArray<T>.Value`
    /// in a shared class's copy, or in Array.Empty's shared method copy over
    /// its T. C# gives each instantiation its own; over the machine word this
    /// code names the copy over object, whose field every instantiation
    /// sharing the code read and wrote: Array.Empty of a sealed class was an
    /// object[], and a cast of it to the class's array threw. Asked of run
    /// time instead, as .NET's shared code asks its generic dictionary for a
    /// type's statics: an entry of this copy's type context, or of the shared
    /// method copy's dictionary, marked "static:Name", which each
    /// instantiation fills with its table for the field or the property --
    /// its ready word and touch, then its address or its accessors
    /// (Lowering.StaticFieldTable, StaticProperty). Read as a call's target
    /// too, where the template shows a field or a property by the name: a
    /// delegate field invoked directly.
    /// </summary>
    private void CanonStaticField(MemberExpr made, MemberExpr source, bool called)
    {
        if (source.StaticSlot >= 0)
        {
            made.StaticSlot = source.StaticSlot;
            made.StaticSelf = new ThisExpr { Context = true, Line = made.Line, Col = made.Col };
            _canonMarked = true;
            return;
        }
        if (source.StaticNeed >= 0)
        {
            made.StaticNeed = source.StaticNeed;
            return;
        }
        if (source.Target is not NameExpr { TypeArgs.Count: > 0 } named) return;
        bool inCopy = _needs is not null;
        bool inClass = _canonSelf && _canonParams is not null && _canonMade is not null;
        if (!inCopy && !inClass) return;
        // THE TEMPLATE'S OWN STATIC FIELD, where its template is in sight. A
        // shared method copy is made with no template table (Specialise): its
        // entry is asked for whatever the name is, and the lowering fills it
        // only for an instantiation that has a static field by the name
        // (TypeContext), the copy reading its own where the entry is 0.
        string path = GenericPath(named.Name, named.TypeArgs.Count, source) ?? Path(named.Name);
        if (_generic.TryGetValue(Arity(path, named.TypeArgs.Count), out TypeDecl? template)
            ? template.Kind is not (TypeKind.Class or TypeKind.Struct)
              || !template.Members.Any(x => x is FieldDecl f && f.Name == source.Name && f.Mods.HasFlag(Mods.Static) && !f.Mods.HasFlag(Mods.Const)
                  || x is PropertyDecl p && p.Name == source.Name && p.Mods.HasFlag(Mods.Static))
                 // A base's, read through this type's name: the lowering
                 // finds it on the instantiation, or holds 0 (TypeContext).
                 && !(template.Bases.Count > 0 && !template.Members.Any(x => x is MemberDecl d && d.Name == source.Name))
            : !inCopy || called)
            return;
        TypeRef written = new() { Name = named.Name, Arguments = named.TypeArgs.ToList(), Line = named.Line, Col = named.Col, MadeFor = "static:" + source.Name };
        if (inCopy)
        {
            if (Need(written, array: false) is int need and >= 0) made.StaticNeed = need;
            return;
        }
        if (!OverCanonParams(written)) return;
        string key = EntryKey(written);
        int at = _canonMade!.FindIndex(t => EntryKey(t) == key);
        if (at < 0)
        {
            at = _canonMade.Count;
            _canonMade.Add(written);
        }
        made.StaticSlot = 2 * _canonParams!.Count + at;
        made.StaticSelf = new ThisExpr { Context = true, Line = made.Line, Col = made.Col };
        _canonMarked = true;
    }

    /// <summary>
    /// A STATIC METHOD OF A GENERIC TYPE COPIED PER ARGUMENT (not Shareable),
    /// CALLED FROM SHARED CODE OVER WHAT ONLY RUN TIME KNOWS -- `Registry<T>.Add(x)`
    /// in a shared class's copy, Lazy's `LazyFactory<T>.Make()`. Its code is
    /// each instantiation's own -- it reads that one's statics, it makes a T
    /// (TypeParam.Made) -- and over the machine word this call named the copy
    /// over object's. As a static field is found (CanonStaticField): an
    /// entry marked "call:Name", which each instantiation fills with its
    /// table of the static methods by that name (Lowering.StaticOverloads),
    /// the call taking the overload it was bound to from it.
    /// </summary>
    private void CanonStaticCall(CallExpr made, CallExpr source)
    {
        if (source.StaticCallSlot >= 0)
        {
            made.StaticCallSlot = source.StaticCallSlot;
            made.CanonSelf ??= new ThisExpr { Context = true, Line = made.Line, Col = made.Col };
            _canonMarked = true;
            return;
        }
        if (source.StaticCallNeed >= 0)
        {
            made.StaticCallNeed = source.StaticCallNeed;
            return;
        }
        if (source.Target is not MemberExpr { TypeArgs.Count: 0, Target: NameExpr { TypeArgs.Count: > 0 } named } member) return;
        bool inCopy = _needs is not null;
        bool inClass = _canonSelf && _canonParams is not null && _canonMade is not null;
        if (!inCopy && !inClass) return;
        // Where the template is in sight, a class with statics of its own
        // and a static, non-generic method by the name (CanonStaticField).
        string path = GenericPath(named.Name, named.TypeArgs.Count, source) ?? Path(named.Name);
        if (_generic.TryGetValue(Arity(path, named.TypeArgs.Count), out TypeDecl? template)
            ? template.Kind is not (TypeKind.Class or TypeKind.Struct) || Shareable(template)
              || !template.Members.Any(x => x is MethodDecl f && f.Name == member.Name && f.Mods.HasFlag(Mods.Static) && f.TypeParams.Count == 0 && !f.IsCtor)
                 // A base's, called through this type's name (StaticsByName
                 // lists the bases' too).
                 && !(template.Bases.Count > 0 && !template.Members.Any(x => x is MemberDecl d && d.Name == member.Name))
            : !inCopy)
            return;
        TypeRef written = new() { Name = named.Name, Arguments = named.TypeArgs.ToList(), Line = named.Line, Col = named.Col, MadeFor = "call:" + member.Name };
        if (inCopy)
        {
            if (Need(written, array: false) is int need and >= 0) made.StaticCallNeed = need;
            return;
        }
        if (!OverCanonParams(written)) return;
        string key = EntryKey(written);
        int at = _canonMade!.FindIndex(t => EntryKey(t) == key);
        if (at < 0)
        {
            at = _canonMade.Count;
            _canonMade.Add(written);
        }
        made.StaticCallSlot = 2 * _canonParams!.Count + at;
        made.CanonSelf ??= new ThisExpr { Context = true, Line = made.Line, Col = made.Col };
        _canonMarked = true;
    }

    /// <summary>
    /// A CONSTRUCTED TYPE OVER THE PARAMETERS, TESTED OR CAST TO in the
    /// canonical class copy's instance code -- `source is ICollection<T>` in
    /// List's copy constructor, `as IReadOnlyList<T>`, `(IList<T>)x`. Over the
    /// machine word it is the __canon instantiation, which no object of a
    /// sharing instantiation lists: a List of KernelModule implements
    /// ICollection of KernelModule. So it is marked, as `new X<T>()` is
    /// (CanonMadeObject), to read the instantiation's own descriptor from
    /// the object's type context, after the parameters' entries: the same
    /// list, an interface's entry its interface descriptor. Every argument
    /// one of this copy's parameters; a class or an interface.
    /// </summary>
    private T CanonTested<T>(T made, T source, TypeRef written) where T : Node, ICanonSlot
    {
        if (source.CanonSlot >= 0)
        {
            made.CanonSlot = source.CanonSlot;
            made.CanonSelf = new ThisExpr { Context = true, Line = made.Line, Col = made.Col };
            _canonMarked = true;
            return made;
        }
        // An array of one too (`is List<T>[]`): its entry is the array's
        // descriptor, which the Binder resolves by its element.
        if (!_canonSelf || _canonParams is null || _canonMade is null || written.ArrayRank > 1 || written.PointerDepth != 0
            || !OverCanonParams(written))
        {
            return made;
        }
        string name = GenericPath(written.Name, written.Args.Count, source) ?? Path(written.Name);
        // A STRUCT too (`o is KeyValuePair<T, int>`): its entry is its box's.
        if (!_generic.TryGetValue(Arity(name, written.Args.Count), out TypeDecl? template)
            || template.Kind is not (TypeKind.Class or TypeKind.Interface or TypeKind.Struct))
        {
            return made;
        }
        string key = EntryKey(written);
        int at = _canonMade.FindIndex(t => EntryKey(t) == key);
        if (at < 0)
        {
            at = _canonMade.Count;
            _canonMade.Add(written);
        }
        made.CanonSlot = 2 * _canonParams.Count + at;
        made.CanonSelf = new ThisExpr { Context = true, Line = made.Line, Col = made.Col };
        _canonMarked = true;
        return made;
    }

    /// <summary>
    /// A SHARED METHOD COPY'S DICTIONARY IN THE TYPE CONTEXT OF THE CLASS WHOSE
    /// CODE CALLS IT (CallExpr.HiddenNeeds): each call the binder found in a
    /// canonical copy's code, its needs placed among what that copy makes
    /// (CanonMadeWritten) as one run -- the run already there when the same
    /// list is, at the end otherwise -- and each instantiation sharing the
    /// copy given them over its own arguments (CanonMade), which makes them.
    /// The binder resolves the new entries (CanonMadeTypes) and lowering lays
    /// them in each instantiation's table (TypeContext).
    /// </summary>
    private void PlaceNeeds(CompilationUnit unit)
    {
        foreach (TypeDecl canonical in unit.Types)
        {
            if (canonical.CanonMadeWritten is not { } written) continue;
            // A LAMBDA'S CLOSURE AS EACH INSTANTIATION'S (LambdaExpr.CanonFace):
            // one entry each, marked as that lambda's.
            if (canonical.NeedLambdas is { Count: > 0 } lambdas)
            {
                foreach (LambdaExpr lam in lambdas)
                {
                    if (lam.CanonEntry >= 0 || lam.CanonFace is not { } face) continue;
                    string key = EntryKey(face);
                    int at = written.FindIndex(t => EntryKey(t) == key);
                    if (at < 0) { at = written.Count; written.Add(face); }
                    lam.CanonEntry = at;
                }
                canonical.NeedLambdas = null;
            }
            // A SHARED STRUCT HELD OVER ITS PARAMETERS (TypeDecl.NeedContexts):
            // one entry each, its instantiation's context token.
            if (canonical.NeedContexts is { Count: > 0 } contexts)
            {
                foreach (TypeRef face in contexts)
                {
                    string key = EntryKey(face);
                    if (!written.Any(t => EntryKey(t) == key)) written.Add(face);
                }
                canonical.NeedContexts = null;
            }
            if (canonical.NeedCalls is not { Count: > 0 } calls) continue;
            foreach (CallExpr call in calls)
            {
                if (call.HiddenNeedBase >= 0 || call.HiddenNeeds is not { Count: > 0 } needs) continue;
                List<string> keys = needs.Select(NeedKey).ToList();
                int at = -1;
                for (int start = 0; start + keys.Count <= written.Count && at < 0; start++)
                {
                    bool same = true;
                    for (int k = 0; k < keys.Count && same; k++) same = NeedKey(written[start + k]) == keys[k];
                    if (same) at = start;
                }
                if (at < 0)
                {
                    at = written.Count;
                    written.AddRange(needs);
                }
                call.HiddenNeedBase = at;
            }
            canonical.NeedCalls = null;
        }
        // EVERY INSTANTIATION SHARING A COPY makes what the copy's list now
        // says, over its own arguments -- whatever placed it, and whenever:
        // one this round made, or one a demand had the round begin again for.
        Dictionary<string, TypeDecl> canonicals = new(StringComparer.Ordinal);
        foreach (TypeDecl t in unit.Types)
            if (t.CanonMadeWritten is not null) canonicals[t.Name] = t;
        if (canonicals.Count == 0) return;
        (string, string, FileScope?, bool) was = (_scope, _inNamespace, _usings, _libraryCode);
        try
        {
            foreach (TypeDecl sharing in unit.Types)
            {
                if (sharing.Kind is not (TypeKind.Class or TypeKind.Struct)) continue;
                TypeDecl? canonical = sharing.CanonMadeWritten is not null ? sharing
                    : sharing.Canon is string name && canonicals.TryGetValue(name, out TypeDecl? found) ? found : null;
                if (canonical?.CanonMadeWritten is not { } written || (sharing.CanonMade?.Count ?? 0) >= written.Count
                    || canonical.Template is not string path
                    || !_generic.TryGetValue(Arity(path, canonical.TemplateArgs.Count), out TypeDecl? template))
                {
                    continue;
                }
                LeaveScope(ScopeOf(template));
                Dictionary<string, TypeRef> map = JobMap(template, sharing.TemplateArgs);
                List<TypeRef> made = sharing.CanonMade ??= new List<TypeRef>();
                for (int k = made.Count; k < written.Count; k++) made.Add(Sub(written[k], map));
            }
        }
        finally
        {
            LeaveScope(was);
        }
    }

    /// <summary>
    /// Whether a constructed type written in the canonical copy's instance
    /// code is made over this copy's parameters: each one it mentions, at
    /// any depth -- `Holder<T>`, `Holder<Wrap<T>>`, `Pair<T, string>` -- one
    /// of this copy's (_canonParams), at least one, and no generic method's
    /// own, which the copy of that method puts in later and no table entry
    /// of this class can know.
    /// </summary>
    private bool OverCanonParams(TypeRef written)
    {
        bool any = false;
        bool Over(TypeRef a)
        {
            if (a.PointerDepth != 0) return false;
            if (a.Args.Count == 0)
            {
                if (_canonParams!.ContainsKey(a.Name)) { any = true; return true; }
                return !_methodParams.Contains(a.Name);
            }
            foreach (TypeRef inner in a.Args) if (!Over(inner)) return false;
            return true;
        }
        foreach (TypeRef a in written.Args) if (!Over(a)) return false;
        return any;
    }

    /// <summary>A shared method copy's type parameters that only run time knows, by name: their places (Specialise, Shaped).</summary>
    private Dictionary<string, int>? _shapeParams;

    /// <summary>The shared method copy's dictionary as it is found (MethodDecl.CopyNeeds), or null outside one.</summary>
    private List<TypeRef>? _needs;

    /// <summary>The lambdas of the canonical copy being made, counted in its text's order (LambdaExpr.CanonOrdinal).</summary>
    private int _canonLambdas;

    /// <summary>A canonical class's generic method's copy (ClassDictionary): its dictionary names types over the class's parameters and its own.</summary>
    private bool _classDictionary;

    /// <summary>The same, of an instance method: a class test over them is asked of the object, the class's from `this` (Shaped).</summary>
    private bool _classShape;

    /// <summary>
    /// A TYPE A SHARED METHOD COPY MAKES OVER ITS OWN TYPE PARAMETERS THAT ONLY
    /// RUN TIME KNOWS -- `new List<U>()`, `new U[n]`, `typeof(Box<U>)` --
    /// given an entry of the copy's dictionary (NewExpr.NeedSlot): over object
    /// it is List of object, which no caller meant. At any depth --
    /// `List<List<U>>`, `Task<U[]>` -- as its callers spell it over theirs
    /// (Binder.SpeltFor, PlaceNeeds), one word to the copy whatever U is.
    /// Written as the template writes it; the same type twice is one entry.
    /// </summary>
    private int Need(TypeRef written, bool array)
    {
        if (_needs is null || written.PointerDepth != 0 || written.ArrayRank != 0) return -1;
        bool hidden = false, own = false, ofClass = false;
        if (written.Args.Count == 0)
        {
            if (!array || _shapeParams?.ContainsKey(written.Name) != true) return -1;
            hidden = true;
        }
        bool Over(TypeRef a)
        {
            if (a.PointerDepth != 0) return false;
            if (a.Args.Count > 0) return a.Args.All(Over);
            if (_shapeParams?.ContainsKey(a.Name) == true) hidden = true;
            // A METHOD PARAMETER THE COPY KNOWS beside the class's that only
            // run time knows: Derived<T, K> at K = string is the caller's to
            // name for each T (ClassDictionary). Anywhere else the copy's own.
            else if (_methodParams.Contains(a.Name)) { if (!_classDictionary) return false; own = true; }
            else if (a.Name == CanonName && a.CanonIndex >= 0) ofClass = true;
            return true;
        }
        if (!written.Args.All(Over)) return -1;
        if (!hidden && !(_classDictionary && ofClass && own)) return -1;
        TypeRef need = array
            ? new TypeRef { Name = written.Name, Arguments = written.Args.ToList(), ArrayRank = 1, Line = written.Line, Col = written.Col }
            : written;
        string key = NeedKey(need);
        int at = _needs.FindIndex(n => NeedKey(n) == key);
        if (at < 0)
        {
            at = _needs.Count;
            _needs.Add(need);
        }
        return at;
    }

    /// <summary>
    /// A TEST OR A CAST TO A GENERIC INTERFACE OVER A SHARED METHOD COPY'S
    /// OWN TYPE PARAMETERS -- `o is IList<U> l` in a copy whose U only run
    /// time knows (CopyName). Over the machine word the copy names IList of
    /// object, which a list of strings does not implement; so the arguments
    /// are kept as written (ICanonShape), U's as the hidden argument it is,
    /// and the binder and the lowering ask the object for the interface of
    /// that family over those arguments (Runtime.ShapedAs).
    ///
    /// Every argument U itself or no mention of any such parameter: an
    /// argument made over U (`IList<List<U>>`) has no descriptor any call
    /// hands in, and stays the copy's own answer. Whether the type is an
    /// interface is the binder's to say, which knows what it names.
    ///
    /// ONLY INTERFACES. A class test, typeof(U), `new List<U>()` and an
    /// array of U keep the copy over object's answer, as before. Option 1,
    /// left for later: a hidden type-context table for the copy like a
    /// shared class's (TypeContext), made by every caller, with the
    /// descriptors of each class the copy makes or tests over U -- which
    /// needs those classes' descriptors made at each caller's arguments,
    /// and so each caller's unit to instantiate them.
    /// </summary>
    private void Shaped<T>(T made, T source, TypeRef written, Dictionary<string, TypeRef> map) where T : Node, ICanonShape
    {
        if (source.ShapeArgs is { } kept)
        {
            made.ShapeArgs = SubAll(kept, map);
            return;
        }
        if (_shapeParams is null && !_classShape || written.Args.Count == 0 || written.Args.Count > CanonShape.MostArguments
            || written.ArrayRank != 0 || written.PointerDepth != 0)
        {
            return;
        }
        bool any = false, ofClass = false, own = false, deep = false;
        foreach (TypeRef a in written.Args)
        {
            bool bare = a.Args.Count == 0 && a.ArrayRank == 0 && a.PointerDepth == 0;
            if (bare && _shapeParams?.ContainsKey(a.Name) == true) any = true;
            else if (MentionsShaped(a)) return;
            else if (bare && a.Name == CanonName && a.CanonIndex >= 0) ofClass = true;
            else if (bare && _methodParams.Contains(a.Name)) own = true;
            else if (MentionsClassCanon(a)) deep = true;
        }
        // `o is Derived<T, K>` in a canonical class's copy at K = string:
        // asked of the object, T read from `this` (Lowering.ShapeOf).
        if (any || _classShape && ofClass && own && !deep)
        {
            made.ShapeArgs = SubAll(written.Args, map);
        }
    }

    private static bool MentionsClassCanon(TypeRef a) => a.Name == CanonName && a.CanonIndex >= 0 || a.Args.Any(MentionsClassCanon);

    private bool MentionsShaped(TypeRef a)
        => _shapeParams is not null && (_shapeParams.ContainsKey(a.Name) || a.Args.Any(MentionsShaped));

    private static Dictionary<string, int> CanonParams(TypeDecl template)
    {
        Dictionary<string, int> places = new(StringComparer.Ordinal);
        for (int i = 0; i < template.TypeParams.Count; i++) places[template.TypeParams[i].Name] = i;
        return places;
    }

    /// <summary>
    /// A copied expression of the canonical class copy that asks for a type
    /// parameter at run time, marked with the entry that answers it
    /// (ICanonSlot): the parameter itself, or -- `array`, or `arrayToo` and
    /// written `T[]` -- an array of it. Anything else asked of T stays the
    /// machine word's answer.
    /// </summary>
    private T Canon<T>(T made, T source, TypeRef written, bool arrayToo, bool array = false) where T : Expr, ICanonSlot
    {
        // A COPY ALREADY MARKED keeps its mark when it is copied again: a
        // made declaration passes through the next round with its bodies
        // rewritten.
        if (source.CanonSlot >= 0)
        {
            made.CanonSlot = source.CanonSlot;
            made.CanonSelf = new ThisExpr { Context = true, Line = made.Line, Col = made.Col };
            _canonMarked = true;
            return made;
        }
        // A test or a cast to a constructed type over the parameters reads
        // that type's own descriptor; a typeof or an array of one stays the
        // machine word's, as it was.
        // AN ARRAY OF ONE MADE (`new Box<T>[n]`): the entry is that array's
        // descriptor, as an array tested for is (`is Box<T>[]`), so the
        // array is made with the element type it holds.
        if (written.Args.Count != 0 && made is NewExpr && array)
        {
            return written.ArrayRank == 0 && written.PointerDepth == 0
                ? CanonTested(made, source, new TypeRef
                {
                    Name = written.Name, Arguments = written.Args.ToList(), ArrayRank = 1, Line = written.Line, Col = written.Col,
                })
                : made;
        }
        if (written.Args.Count != 0) return made is IsExpr or AsExpr or CastExpr or TypeOfExpr && !array ? CanonTested(made, source, written) : made;
        if (!_canonSelf || _canonParams is null || written.PointerDepth != 0
            || !_canonParams.TryGetValue(written.Name, out int place))
        {
            return made;
        }
        if (written.ArrayRank == 0)
        {
            made.CanonSlot = 2 * place + (array ? 1 : 0);
        }
        else if (written.ArrayRank == 1 && arrayToo && !array)
        {
            made.CanonSlot = 2 * place + 1;
        }
        else
        {
            return made;
        }
        made.CanonSelf = new ThisExpr { Context = true, Line = made.Line, Col = made.Col };
        _canonMarked = true;
        return made;
    }

    /// <summary>The name a specialisation gets. Readable on purpose: it appears in diagnostics.</summary>
    // ONE COPY OF EACH NAME (Interned, per unit): a name is
    // made again wherever a specialisation is spelled, and half the bytes
    // of the strings a large unit held were second and later copies.
    internal static string MangledName(string baseName, List<TypeRef> args)
        => Interned.Name(Spelled(baseName, args));

    /// <summary>
    /// `base$arg$arg`, each argument as written with `<` as `_`, `>` dropped
    /// and `, ` as `_`. ONE BUILDER, ONE STRING: spelt as a Replace chain on
    /// each argument's text and a Join of those, a name was some eight
    /// strings to make one -- at every generic reference the monomorphiser
    /// and the binder look up.
    /// </summary>
    private static string Spelled(string baseName, List<TypeRef> args)
    {
        System.Text.StringBuilder b = Interned.Builder();
        b.Append(baseName).Replace('.', '$');
        foreach (TypeRef a in args)
        {
            b.Append('$');
            int start = b.Length;
            a.AppendTo(b);
            Mangle(b, start);
        }
        // ENDED, WHERE THE LAST ARGUMENT ENDS IN `]`, `?` OR `!`, by one more
        // `!`, as Mangle keeps the `>` that closes such a list:
        // `KeyValuePair<string, string[]>` is `KeyValuePair$string$string[]!`,
        // never the text of an array of `KeyValuePair$string$string`, and
        // `IBox<Pair<string, string[]>>` (`...[]!!`) never `IBox<Pair<string,
        // string>[]>` (`...[]!`).
        if (args.Count > 0 && b.Length > 0 && b[^1] is ']' or '?' or '!') b.Append('!');
        return Interned.Return(b);
    }


    /// <summary>
    /// A type's text from <paramref name="start"/> on, mangled in place as a
    /// specialisation's name spells it: `<` as `_`, a closing `>` dropped (or
    /// `!` after an array or nullable argument), `, ` as `_` and `.` as `$`.
    ///
    /// AN ARGUMENT THAT IS A SPECIALISATION ALREADY keeps its own `$`s as
    /// `_`, the spelling its written form has: `Func<Task<int>>`, its
    /// argument made `Task$int` first, was `Func$Task$int` -- the very name
    /// of `Func<Task, int>` -- and a program with both had one class for two
    /// delegates, the second's Invoke missing. Spelled `Func$Task_int`, a `$`
    /// is only ever a separator between arguments (or a nested type's dot).
    /// </summary>
    internal static void Mangle(System.Text.StringBuilder b, int start)
    {
        int to = start;
        for (int from = start; from < b.Length; from++)
        {
            char c = b[from];
            // A `>` CLOSING A LIST WHOSE LAST ARGUMENT ENDS IN `]`, `?` OR AN
            // EARLIER `!` -- an array, a nullable, such a list -- is kept as
            // `!`, as Spelled ends such a name; any other is dropped. Dropped there too, `KeyValuePair<string, string[]>`
            // and `KeyValuePair<string, string>[]` were both
            // `KeyValuePair_string_string[]` -- and the settled name of the
            // first, `KeyValuePair$string$string[]`, the second's text -- so a
            // program with both, the compiler's own sources beside X.509's
            // attributes, had one class for two types and neither's members.
            if (c == '>')
            {
                if (to == start || b[to - 1] is not (']' or '?' or '!')) continue;
                c = '!';
            }
            if (c == '<' || c == '$') c = '_';
            // A NESTED ARGUMENT KEEPS ITS OUTER, spelled with the separator
            // this name already uses: the dot is how a nested type is KEYED,
            // and a specialisation is not one.
            else if (c == '.') c = '$';
            else if (c == ',')
            {
                // `, ` once the `>`s are gone, as the chain this replaces
                // dropped them before it looked for the comma's space.
                int next = from + 1;
                while (next < b.Length && b[next] == '>') next++;
                if (next < b.Length && b[next] == ' ')
                {
                    c = '_';
                    from = next;
                }
            }
            b[to++] = c;
        }
        b.Length = to;
    }

    /// <summary>How a generic template is keyed: its name and how many type parameters it takes.</summary>
    private static string Arity(string name, int count) => Interned.WithArity(name, count);

    internal static string TemplatePath(TypeDecl type)
        => type.Outer is null ? type.Name : type.Outer + "." + type.Name;

    /// <summary>Type arguments already spelt where they were written, and their copies (Qualify).</summary>
    private readonly HashSet<TypeRef> _settled = new(ReferenceEqualityComparer.Instance);

    /// <summary>A type argument, and everything inside it, as spelt where it was written.</summary>
    private void Settled(TypeRef r)
    {
        if (!_settled.Add(r))
        {
            return;
        }
        foreach (TypeRef a in r.Args)
        {
            Settled(a);
        }
        if (r.UseArgs is not null)
        {
            foreach (TypeRef a in r.UseArgs)
            {
                Settled(a);
            }
        }
    }

    /// <summary>Paths of the program's types moved aside: old path to new (MoveAside).</summary>
    private readonly Dictionary<string, string> _movedAside = new(StringComparer.Ordinal);

    /// <summary>Whether the declaration being rewritten is the library's.</summary>
    private bool _libraryCode;

    /// <summary>A program's type that took a library type's name, moved aside under TypeDecl.ProgramHome.</summary>
    private void MoveAside(TypeDecl program)
    {
        string before = TemplatePath(program);
        program.MovedAside = true;
        program.Outer = program.Outer is null ? TypeDecl.ProgramHome : TypeDecl.ProgramHome + "." + program.Outer;
        _movedAside[before] = TemplatePath(program);
        if (program.TypeParams.Count > 0) _generic[Arity(TemplatePath(program), program.TypeParams.Count)] = program;
    }

    private string? MovedPath(string path)
    {
        foreach ((string before, string after) in _movedAside)
        {
            if (path == before) return after;
            if (path.StartsWith(before + ".", StringComparison.Ordinal)) return after + path.Substring(before.Length);
        }
        return null;
    }

    /// <summary>A namespace's enclosing one ("" at the top), remembered: every lookup walks outwards.</summary>
    private string Parent(string scope)
    {
        if (_parents.TryGetValue(scope, out string? known)) return known;
        int dot = scope.LastIndexOf('.');
        string parent = dot < 0 ? "" : scope[..dot];
        _parents[scope] = parent;
        return parent;
    }

    private readonly Dictionary<string, string> _parents = new(StringComparer.Ordinal);
    private readonly HashSet<(string Scope, string Name, int Arity)> _absent = new();
    private int _absentAt = -1;

    /// <summary>The aliases, by scope, GenericPath is reading a name's head through now: one met again names itself (`using A = A.B;`) and stops.</summary>
    private readonly HashSet<(string Scope, string Alias)> _aliasHeads = new();

    private string? GenericPath(string name, int arity, Node location)
    {
        bool Candidate(string candidate)
        {
            string key = Arity(candidate, arity);
            if (_generic.ContainsKey(key)) return true;
            // Recorded rather than raised, for the reason Binder.TypeCandidate
            // gives: one template's missing name must not abandon the rewrite
            // of everything else and cost a whole extra round.
            // Once a name, and a copy, as Binder.TypeCandidate hands it: the key
            // is built to be looked up and dropped.
            if (_requireDeclaration is null || _demanded.Contains(key)) return false;
            string kept = key.Substring(0);
            _demanded.Add(kept);
            try { _requireDeclaration(kept); }
            catch (Metadata.DeclarationDemand demand) { _templateBatch.Add(demand); }
            return false;
        }
        // A NAME ASKED IN A NAMESPACE THAT HAS NO SUCH TEMPLATE is asked again
        // from every use, and was spelt `scope.name` and its arity key each time
        // to be told no. Remembered by its parts while the templates known stay
        // the same (a demanded declaration arriving adds one and clears it).
        bool Joined(string scope, out string candidate)
        {
            if (_generic.Count != _absentAt) { _absent.Clear(); _absentAt = _generic.Count; }
            if (_absent.Contains((scope, name, arity))) { candidate = ""; return false; }
            candidate = scope + "." + name;
            if (Candidate(candidate)) return true;
            if (_generic.Count == _absentAt) _absent.Add((scope, name, arity));
            return false;
        }
        string? Imports(string scope)
        {
            if (_usings is null) return null;
            foreach (var alias in _usings.Aliases)
                if (alias.In == scope && alias.Alias == name && Candidate(alias.Target)) return alias.Target;
            // A DOTTED NAME WHOSE HEAD IS AN ALIAS WRITTEN HERE is the alias's
            // -- `G.List<T>` under `using G = System.Collections.Generic;` in
            // this block -- before any type of the head's name further out, a
            // program's class G with a List of its own in the global namespace
            // included: C# reads a level's members and then its directives
            // before the next level out. Not through an alias already being
            // read through, which names itself (`using A = A.B;`).
            int head = name.IndexOf('.');
            if (head > 0)
                foreach (var alias in _usings.Aliases)
                    if (alias.In == scope && alias.Alias == name[..head] && _aliasHeads.Add((scope, alias.Alias)))
                    {
                        try { return GenericPath(alias.Target + name[head..], arity, location); }
                        finally { _aliasHeads.Remove((scope, alias.Alias)); }
                    }
            string? found = null;
            foreach (var import in _usings.Imports)
            {
                if (import.In != scope) continue;
                if (!Joined(import.Namespace, out string candidate)) continue;
                if (found is not null && found != candidate)
                    throw new CompileError(_file, location.Line, location.Col, "ambiguous generic type '" + name + "': " + found + " or " + candidate);
                found = candidate;
            }
            return found;
        }
        foreach (string from in new[] { _scope, _inNamespace })
            for (string scope = from; scope.Length > 0; )
            {
                if (Joined(scope, out string candidate)) return candidate;
                if (Imports(scope) is { } imported) return imported;
                scope = Parent(scope);
            }
        // The program's own template where it took a library one's name (MoveAside).
        if (!_libraryCode && _movedAside.TryGetValue(name, out string? mine) && Candidate(mine)) return mine;
        if (Candidate(name)) return name;
        if (Imports("") is { } global) return global;

        // OTHERWISE A QUALIFIED NAME NAMES ITS LAST PART, as Binder.Resolve
        // reads one: `System.Collections.Generic.Dictionary<TKey,TValue>` is the
        // Dictionary the library declares at the top level, because
        // namespaces are not a tree here and the qualifier has nothing to
        // select between.
        int cut = name.LastIndexOf('.');
        // Qualified by a System namespace: the library's, which keeps its
        // name whatever the program took (MoveAside).
        if (cut >= 0 && name.StartsWith("System.", StringComparison.Ordinal)
            && _generic.TryGetValue(Arity(name[(cut + 1)..], arity), out TypeDecl? system) && Binder.ClassLibrarySide(system))
        {
            return name[(cut + 1)..];
        }
        return cut < 0 ? null : GenericPath(name[(cut + 1)..], arity, location);
    }

    /// <summary>
    /// What the canonical copy of a template is called.
    ///
    /// Computed the same way on both sides of a library boundary -- the library
    /// naming what it compiled, and a consumer naming what it wants to call --
    /// so it lives here rather than being spelled out twice.
    /// </summary>
    public static string CanonNameOf(string name, int arity)
        => MangledName(name, Enumerable.Range(0, arity)
                                       .Select(_ => new TypeRef { Name = CanonName })
                                       .ToList());

    /// <summary>
    /// A type argument as the specialisation is named and made: a reference's
    /// `?` dropped, here and in a tuple's elements, a nullable VALUE type's
    /// kept (Nullable&lt;T&gt; is a type of its own).
    /// </summary>
    private TypeRef WithoutReferenceMarks(TypeRef a)
    {
        bool reference = a.Nullable && (a.ArrayRank > 0 || a.PointerDepth == 0 && IsWord(a));
        // `Expr?[]` is `Expr[]`: a reference element's `?` is a mark, not a
        // type. `int?[]` keeps its, the elements being Nullable<int>.
        bool referenceElements = a.ElementNullable && a.ArrayRank > 0 && a.PointerDepth == 0
            && IsWord(new TypeRef { Name = a.Name, Arguments = a.Args, UseArgs = a.UseArgs });
        bool tuple = a.Name == TypeRef.Tuple && a.Args.Count > 0;
        if (!reference && !referenceElements && !tuple) return a;
        List<TypeRef> args = a.Args;
        if (tuple)
        {
            args = new List<TypeRef>(a.Args.Count);
            foreach (TypeRef item in a.Args) args.Add(WithoutReferenceMarks(item));
        }
        return new TypeRef
        {
            Name = a.Name, Arguments = args, UseArgs = a.UseArgs, ArrayRank = a.ArrayRank,
            Nullable = a.Nullable && !reference, ElementNullable = a.ElementNullable && !referenceElements,
            InnerNullable = a.InnerNullable, PointerDepth = a.PointerDepth, TupleNames = a.TupleNames,
            Written = a.Written, Qualifier = a.Qualifier,
            Line = a.Line, Col = a.Col, AliasName = a.AliasName, AliasLevel = a.AliasLevel,
        };
    }

    /// <summary>
    /// AN ARGUMENT READ THROUGH AN ALIAS (TypeRef.AliasName) where C#'s order
    /// finds the name nearer -- a type of it around the use, or in a namespace
    /// inside the alias's, or imported there -- is that type, as the binder
    /// takes a bare use (Binder.AliasYields): `List<Map>` beside a nested Map
    /// is a list of it, not of the alias's Dictionary. Outward from where it
    /// was written, the types around it and then each namespace, to the
    /// alias's own level, where a member of the name is the binder's CS0576.
    /// The binder's AliasYields asks the same order of a bare use; the two
    /// must say the same.
    /// </summary>
    private TypeRef NearerThanAlias(TypeRef a)
    {
        if (a.AliasName is not string name) return a;
        string level = a.AliasLevel ?? "";
        string start = _scope.Length > 0 ? _scope : _inNamespace;
        // Only from inside the alias's own block's namespace: anywhere else
        // this file's directives are not the alias's, and the binder settles it.
        if (level.Length > 0 && start != level && !start.StartsWith(level + ".", StringComparison.Ordinal)) return a;
        // ONCE A NAME A SCOPE: asked for every marked reference of every copy
        // of every template, the walk and its directives' scans are the same.
        (string, string, object?, string, string) key = (start, _inNamespace, _usings, name, level);
        if (!_nearerThanAlias.TryGetValue(key, out string? nearer))
        {
            nearer = null;
            for (string at = start; at != level; )
            {
                if (HasPath(at, name)) { nearer = at + "." + name; break; }
                if (Named(at, name) is string imported) { nearer = imported; break; }
                if (at.Length == 0) break;
                int cut = at.LastIndexOf('.');
                at = cut < 0 ? "" : at[..cut];
            }
            _nearerThanAlias[key] = nearer;
        }
        return nearer is null ? a : Plain(nearer);
        TypeRef Plain(string full) => new()
        {
            Name = full, ArrayRank = a.ArrayRank, Nullable = a.Nullable, ElementNullable = a.ElementNullable,
            InnerNullable = a.InnerNullable, PointerDepth = a.PointerDepth, Written = a.Written,
            Line = a.Line, Col = a.Col,
        };
    }

    /// <summary>NearerThanAlias's answers, by the scope, namespace, directives, name and alias level asked from.</summary>
    private readonly Dictionary<(string, string, object?, string, string), string?> _nearerThanAlias = new();

    /// <summary>
    /// A type argument's `dynamic` as the specialisation is named and made:
    /// `object`, which is what it is at run time -- Keeper&lt;dynamic&gt; and
    /// Keeper&lt;object&gt; are one class with one set of statics, in C# and
    /// here -- and so too in an array's elements, a tuple's items and a
    /// constructed argument's own arguments. Not where the program has a type
    /// of its own called `dynamic`.
    /// </summary>
    private TypeRef DynamicAsObject(TypeRef a)
    {
        bool bare = a.Name == "dynamic" && a.Args.Count == 0 && a.PointerDepth == 0 && !_paths.Contains("dynamic");
        List<TypeRef> args = a.Args;
        for (int i = 0; i < a.Args.Count; i++)
        {
            TypeRef item = DynamicAsObject(a.Args[i]);
            if (ReferenceEquals(item, a.Args[i])) continue;
            if (ReferenceEquals(args, a.Args)) args = new List<TypeRef>(a.Args);
            args[i] = item;
        }
        if (!bare && ReferenceEquals(args, a.Args)) return a;
        return new TypeRef
        {
            Name = bare ? "object" : a.Name, Arguments = args, UseArgs = a.UseArgs, ArrayRank = a.ArrayRank,
            Nullable = a.Nullable, ElementNullable = a.ElementNullable,
            InnerNullable = a.InnerNullable, PointerDepth = a.PointerDepth, TupleNames = a.TupleNames,
            Written = a.Written, Qualifier = a.Qualifier,
            Line = a.Line, Col = a.Col, AliasName = a.AliasName, AliasLevel = a.AliasLevel,
        };
    }

    /// <summary>
    /// A type argument as the specialisation it names, when it is a
    /// constructed type with nothing open in it: the reference to the copy,
    /// its arguments carried in the name as every rewritten reference carries
    /// them. A tuple, a type parameter's use and anything else as it was.
    /// </summary>
    private TypeRef Constructed(TypeRef a, Node at)
    {
        if (a.Args.Count == 0 || a.Name == TypeRef.Tuple || AnyMentionsMethodParameter(a.Args)) return a;
        string name = Instantiate(a.Name, a.Args, at);
        if (name == a.Name) return a;
        return new TypeRef
        {
            Name = name, ArrayRank = a.ArrayRank, Nullable = a.Nullable, UseArgs = QualifyAll(a.Args),
            ElementNullable = a.ElementNullable, InnerNullable = a.InnerNullable, PointerDepth = a.PointerDepth,
            Written = a.Written, Qualifier = a.Written ? QualifierOf(a.Name) : null,
            Line = a.Line, Col = a.Col, AliasName = a.AliasName, AliasLevel = a.AliasLevel,
        };
    }

    /// <summary>
    /// What a generic was written qualified with, before its last name, for
    /// its copy's reference (TypeRef.Qualifier); null for a bare name. The
    /// library namespace it names where it was written, whole
    /// (LibraryNamespaces.Namespace): `G.List<int>` under `using G =
    /// System.Collections.Generic;`, `Collections.Generic.List<int>` in
    /// namespace System.Mine -- which the copy is not, once it is spliced
    /// into a template of another namespace. Otherwise as written.
    /// </summary>
    private string? QualifierOf(string written)
    {
        int cut = written.LastIndexOf('.');
        if (cut <= 0) return null;
        string qualifier = written[..cut];
        return LibraryNamespaces.Namespace(qualifier, _inNamespace, _scope,
            _usings?.Aliases ?? (IEnumerable<(string, string, string)>)Array.Empty<(string, string, string)>(),
            _programScopes.Contains) ?? qualifier;
    }

    /// <summary>A call's target while it is rewritten: a member with type arguments there is a generic method, not a type.</summary>
    private Node? _callTarget;


    /// <summary>
    /// A CHAIN THAT NAMES A TYPE NESTED IN A GENERIC ONE (`Box&lt;int&gt;.G.List&lt;string&gt;`),
    /// its template's path, or null. The head -- the names up to the first
    /// with arguments, a namespace's included -- is looked up as any generic
    /// name is (GenericPath); what follows must then be a template nested in
    /// it, by its exact name and the arguments of every link, and nothing is
    /// asked for or guessed. Asked whole of GenericPath, every static member
    /// of a generic (`Option&lt;int&gt;.None`) was a probe that asked for a
    /// declaration in every scope, and then for its last name alone: a
    /// template named None anywhere made the member a type.
    /// </summary>
    private string? NestedGenericPath(List<Expr> links, Node location)
    {
        int first = links.FindIndex(link => Chains.Args(link).Count > 0);
        if (first < 0 || first == links.Count - 1) return null;
        string head = string.Join(".", links.Take(first + 1).Select(Chains.Name));
        if (GenericPath(head, Chains.Args(links[first]).Count, location) is not string headPath) return null;
        string path = headPath;
        int arity = Chains.Args(links[first]).Count;
        for (int i = first + 1; i < links.Count; i++)
        {
            path += "." + Chains.Name(links[i]);
            arity += Chains.Args(links[i]).Count;
        }
        return _generic.ContainsKey(Arity(path, arity)) ? path : null;
    }

    /// <summary>`A.B.C` as written, when it is names and dots and nothing else.</summary>
    private static string? DottedPath(Expr e) => e switch
    {
        NameExpr { TypeArgs.Count: 0 } n => n.Name,
        MemberExpr { TypeArgs.Count: 0, NullConditional: false } m when DottedPath(m.Target) is string outer => outer + "." + m.Name,
        _ => null,
    };

    /// <summary>Records that a specialisation is needed and returns its name.</summary>
    private string Instantiate(string name, List<TypeRef> args, Node at)
    {
        // A TYPE ARGUMENT IS SPLICED INTO A COPY OF THE TEMPLATE, and the copy
        // is read in the TEMPLATE's scope rather than in the scope the use was
        // written in. So the argument is qualified here, while the use site is
        // still known: `List<Section>` inside ImageFile becomes a list of
        // ImageFile.Section, which names the same type from anywhere -- and, as
        // importantly, mangles to a different specialisation from a list of
        // Assembler.Section.
        args = args.Select(Qualify).ToList();
        // AN ARGUMENT THAT IS ITSELF CONSTRUCTED IS ITS OWN SPECIALISATION
        // FIRST, so that the argument a copy is made with is the one every
        // other way to name it ends with: an array's IEnumerable asked of
        // `KeyValuePair<string, byte[]>` as written (ArrayIsASequence) and a
        // List's base list over the KeyValuePair already made are one
        // interface, with one T.
        args = args.Select(NearerThanAlias).Select(a => Constructed(a, at)).ToList();
        // ONE SPECIALISATION PER TYPE, AS C# HAS IT: a reference argument's `?`
        // is an annotation, not part of the type. List<(int, Box?)> and
        // List<(int, Box)> are one class at run time and one here; the marks
        // stay with the use (UseArgs), where the checker reads them
        // (Binder.ContextualResult). Spelled with the marks, they were two
        // specialisations the checker could not convert between.
        args = args.Select(WithoutReferenceMarks).ToList();
        // AND A `dynamic` ARGUMENT IS `object`'S (DynamicAsObject): one
        // specialisation, the use keeping its `dynamic` for the checker.
        args = args.Select(DynamicAsObject).ToList();

        string writtenName = name;
        name = GenericPath(name, args.Count, at) ?? Path(name);

        if (!_generic.TryGetValue(Arity(name, args.Count), out TypeDecl? template))
        {
            // NAMED, BUT NOT AT THIS ARITY. Worth telling apart from a name
            // nobody declared: `Func<long>` on a machine that has Func<T,TResult> and
            // Func<T1,T2,TResult> is a real mistake with a specific answer, and
            // "no such type" would send the author looking for a missing file.
            if (_generic.Keys.Any(k => k[..k.LastIndexOf('`')] == name))
            {
                string had = string.Join(" or ",
                    _generic.Keys.Where(k => k[..k.LastIndexOf('`')] == name)
                                 .Select(k => k[(k.LastIndexOf('`') + 1)..])
                                 .Distinct());

                _errors.Add(new CompileError(_file, at.Line, at.Col,
                    $"'{name}' takes {had} type argument(s), not {args.Count}"));
            }
            return writtenName;
        }

        // The one spelling of it, shared with the copy's declaration and with
        // every later round's table of what was claimed (Interned).
        string mangled = Interned.Name(MangledName(name, args));

        // CLAIMED AT THE MOMENT IT IS QUEUED, not when it is finished.
        //
        // A job is taken off the queue BEFORE its body is rewritten, and
        // rewriting that body can name the very specialisation being made --
        // `List<__canon>` mentioning itself, which is what a generic method
        // over `List<T>` produces. Checking the queue and the finished set
        // leaves a window where the name is in neither, and the specialisation
        // is made twice: "'List$__canon' is declared more than once".
        if (!_claimed.Add(mangled))
        {
            return mangled;
        }
        _claimedByRef[mangled] = template.Kind is not (TypeKind.Struct or TypeKind.Enum);

        // DOES THIS NEED CODE OF ITS OWN, or is it the same instructions as a
        // copy that already exists?
        //
        // Every word-shaped argument produces identical code, so the first such
        // instantiation causes the canonical copy to be named and every one
        // after it links to the same place. `List<long>`, `List<string>` and
        // `List<Node>` are three types and one routine.
        //
        // The canonical copy is asked for even when the template is OURS: a
        // library that instantiates its own generic twice should not carry it
        // twice either, and the same redirection does both.
        bool word = args.All(IsWord);
        string? canon = null;

        if (word && template.TypeParams.Count > 0 && Shareable(template))
        {
            canon = Canonicalise(template);

            if (canon == mangled)
            {
                canon = null;               // this IS the canonical copy
                // MADE OVER ITS OWN PARAMETERS, each __canon the place it is
                // (TypeRef.CanonIndex), as Canonicalise makes it -- not over
                // the use that named it first: `Comparer<__canon>` written in
                // a Dictionary's shared copy over its V carries V's place, 1,
                // and the copy made from that read its T at the type
                // context's second entry, in one unit and not in another.
                args = template.TypeParams
                    .Select((p, i) => new TypeRef { Name = CanonName, CanonIndex = i, Line = template.Line, Col = template.Col })
                    .ToList();
            }
        }

        // External only when the code is in another image. A specialisation of
        // our own template is compiled here even when it shares -- it shares
        // with a copy that is also here.
        _pending.Enqueue(new Job(template, args, mangled, canon != null && template.External, canon));
        return mangled;
    }

    // ---- rewriting ---------------------------------------------------------

    /// <summary>
    /// The type parameters of the generic method being rewritten, if any.
    /// </summary>
    private readonly HashSet<string> _methodParams = new(StringComparer.Ordinal);

    /// <summary>
    /// The type parameters of the template being copied that are `where T :
    /// struct`: over them `T?` is Nullable of what T is bound to, not T
    /// (see Sub).
    /// </summary>
    private readonly HashSet<string> _structParams = new(StringComparer.Ordinal);

    /// <summary>Specialisations queued or finished, by name.</summary>
    private readonly HashSet<string> _claimed = new(StringComparer.Ordinal);

    /// <summary>
    /// A method's type parameter, standing where a type argument goes, as the
    /// canonical machine word it will be at run time.
    /// </summary>
    private TypeRef Canonical(TypeRef r)
        => r.Args.Count == 0 && r.ArrayRank == 0 && r.PointerDepth == 0 && _methodParams.Contains(r.Name)
         ? new TypeRef { Name = CanonName, Nullable = r.Nullable, Line = r.Line, Col = r.Col }
         : r;

    /// <summary>Whether a type mentions a type parameter of the method being copied.</summary>
    // Loops, not Any over the method group: that made a delegate at every
    // level of every type reference substituted.
    private bool MentionsMethodParameter(TypeRef a)
        => (a.Args.Count == 0 && _methodParams.Contains(a.Name)) || AnyMentionsMethodParameter(a.Args);

    private bool AnyMentionsMethodParameter(List<TypeRef> types)
    {
        foreach (TypeRef t in types)
        {
            if (MentionsMethodParameter(t)) return true;
        }
        return false;
    }

    /// <summary>
    /// Each of a list of types substituted, in a loop: `Select(a => Sub(a,
    /// map))` made a closure over the map for every type with arguments the
    /// copies were made of, a million a self-hosted unit, all the collector's.
    /// </summary>
    /// <summary>Each of these qualified, into a list made at its size.</summary>
    private List<TypeRef> QualifyAll(List<TypeRef> types)
    {
        List<TypeRef> made = new(types.Count);
        foreach (TypeRef t in types) made.Add(Qualify(t));
        return made;
    }

    private List<TypeRef> SubAll(List<TypeRef> types, Dictionary<string, TypeRef> map)
    {
        List<TypeRef> made = new(types.Count);
        SubInto(made, types, map);
        return made;
    }

    private void SubInto(List<TypeRef> into, List<TypeRef> types, Dictionary<string, TypeRef> map)
    {
        foreach (TypeRef t in types) into.Add(Sub(t, map));
    }

    private TypeRef Sub(TypeRef r, Dictionary<string, TypeRef> map)
    {
        // A TYPE PARAMETER OF THE ALIAS'S NAME is the parameter (C#: the type
        // parameters before any namespace or directive), though the parser read
        // the name through the alias (TypeRef.AliasName).
        if (r.AliasName is string aliased && map.ContainsKey(aliased))
            r = new TypeRef
            {
                Name = aliased, ArrayRank = r.ArrayRank, Nullable = r.Nullable, ElementNullable = r.ElementNullable,
                InnerNullable = r.InnerNullable, PointerDepth = r.PointerDepth, Written = r.Written, Line = r.Line, Col = r.Col,
            };
        // AND A NEARER TYPE OF IT (NearerThanAlias), settled here, where the
        // name is first rewritten, so no copy made of it later -- an array's
        // element, an initialiser's -- reads the alias's target instead.
        else if (r.AliasName is not null)
            r = NearerThanAlias(r);
        // A bare type parameter becomes whatever it was bound to, keeping any
        // array rank or nullability written at the USE site.
        // THE STARS SURVIVE THE SUBSTITUTION, on both paths. Dropping them
        // turns a `T*` inside a template into a plain T once specialised, and
        // the checker then reports that a value cannot be dereferenced -- in a
        // library file the author never edited. Same family as the object
        // initialiser and the indexer parameters below.
        if (r.Args.Count == 0 && map.TryGetValue(r.Name, out TypeRef? bound))
        {
            // WHERE THE '?' LANDS depends on which side the array came from.
            //
            // `T[]` with T bound to `string?` is an array of nullable strings,
            // not a nullable array of strings. Both were spelled by OR-ing the
            // two flags together, which put the '?' on the outermost thing --
            // so List<string?> declared its backing store as `string[]?` and
            // every use of it inside std.cor became a possible null
            // dereference, in a library file the author never touched.
            //
            // The rule: an array written at the USE site takes the bound type's
            // nullability on its ELEMENT, because that is what was substituted
            // into the element position. A '?' written at the use site is the
            // array's own.
            bool arrayFromUse = r.ArrayRank > 0;

            // `T?` ON AN UNCONSTRAINED T IS AN ANNOTATION, NOT A CELL.
            //
            // C# 9 settled this: without `where T : struct` the '?' on a type
            // parameter says only that the value may be absent, and for a
            // value type T the type is still T. Or-ing the flag together made
            // `T?` into Nullable<int> once T was int, so std.cor's
            // FirstOrDefault -- declared `T?`, as .NET declares it -- handed
            // back the address of a cell where the caller read an int, and a
            // List<int> answered with a pointer.
            //
            // A '?' written at the USE site -- `Pick<string?>` -- is the
            // bound type's own and is kept.
            //
            // `where T : struct` IS THE EXCEPTION C# MAKES: over it `T?` is
            // Nullable<T>, a real cell with a HasValue, and stays one in the
            // copy. Without this `Equal<T>(T? a, T? b) where T : struct` over
            // Path took two Paths and refused the Path? it was written for.
            // A STRUCT SPECIALISATION IS A VALUE TOO: `KeyValuePair<string,
            // Source>` arrives as the copy `KeyValuePair$string$Source` or as
            // the template's name with its arguments, and MinBy's `T?` over it
            // is still the pair, not a cell holding one.
            // AND A TUPLE: `(string Callee, int Argument)` arrives as
            // ValueTuple with its element types, a struct no unit declares,
            // and FirstOrDefault's `T?` over it made the copy hand back a
            // Nullable cell where every caller read the tuple -- the
            // has-value flag read as Callee.
            bool valueBound = bound.ArrayRank == 0 && bound.PointerDepth == 0
                && (Narrow.Contains(bound.Name) || ByValue(bound.Name)
                    || bound.Name == TypeRef.Tuple && bound.Args.Count > 0
                    || bound.Name is "long" or "ulong" or "nint" or "nuint" or "decimal"
                    || _madeValue.Contains(bound.Name)
                    || bound.Args.Count > 0 && _generic.TryGetValue(Arity(bound.Name, bound.Args.Count), out TypeDecl? template)
                       && template.Kind == TypeKind.Struct);

            TypeRef substituted = new TypeRef
            {
                Name = bound.Name,
                ArrayRank = r.ArrayRank + bound.ArrayRank,
                Nullable = arrayFromUse ? r.Nullable
                         : ((r.Nullable && (!valueBound || _structParams.Contains(r.Name))) || bound.Nullable),
                // An ARRAY bound's own `?` marks the inner array (InnerNullable
                // below), not the element: T = long[]? in T[] is long[]?[],
                // whose longs are not long?.
                ElementNullable = arrayFromUse
                                ? bound.Nullable && bound.ArrayRank == 0 || bound.ElementNullable
                                  // `T?[]` over a struct-constrained T is an
                                  // array of Nullable<T>, as `T?` is one.
                                  || r.ElementNullable && bound.ArrayRank == 0 && _structParams.Contains(r.Name)
                                : r.ElementNullable || bound.ElementNullable,
                // The bound's marks sit inside; the use's marks sit above
                // them, shifted by the bound's rank, and the bound's own
                // '?' becomes a mark where its brackets end.
                InnerNullable = bound.InnerNullable | (r.InnerNullable << bound.ArrayRank)
                    | (bound.ArrayRank > 0 && r.ArrayRank > 0 && bound.Nullable ? 1 << (bound.ArrayRank - 1) : 0),
                PointerDepth = r.PointerDepth + bound.PointerDepth,
                Arguments = bound.Args.ToList(),
                UseArgs = bound.UseArgs,

                // AND THE ELEMENT NAMES, when what T was bound to is a tuple.
                // `List<(int At, string Label)>` substitutes the whole tuple in
                // here, and a copy that kept its shape but lost its names left
                // `l[0].Label` reporting that the element does not exist.
                TupleNames = bound.TupleNames is null ? null : new List<string>(bound.TupleNames),
                // Which shared type argument it stands for, if any (CanonIndex),
                // and whether it is the bound's array as a whole (its brackets
                // the innermost).
                CanonIndex = bound.CanonIndex,
                CanonWhole = bound.CanonWhole,
                Line = r.Line, Col = r.Col,
            };
            _settled.Add(substituted);
            return substituted;
        }

        // A TUPLE TYPE IS NEVER INSTANTIATED. There is no template called
        // ValueTuple to make a copy of -- the checker writes the class once it
        // knows the element types -- so its arguments are substituted and the
        // shape is left exactly as it was, names and all.
        if (r.Name == TypeRef.Tuple)
        {
            TypeRef tuple = new()
            {
                Name = r.Name, ArrayRank = r.ArrayRank, Nullable = r.Nullable,
                ElementNullable = r.ElementNullable, InnerNullable = r.InnerNullable,
                PointerDepth = r.PointerDepth,
                TupleNames = r.TupleNames is null ? null : new List<string>(r.TupleNames),
                Written = r.Written, Qualifier = r.Qualifier,
                Line = r.Line, Col = r.Col, AliasName = r.AliasName, AliasLevel = r.AliasLevel,
            };

            SubInto(tuple.Arguments, r.Args, map);
            return tuple;
        }

        // A METHOD'S OWN TYPE PARAMETER, USED AS A TYPE ARGUMENT, IS THE
        // CANONICAL WORD.
        //
        // `List<T>` inside `Join<T>` is not a request to specialise List for a
        // type called T -- there is no such type. It is a list of whatever T
        // turns out to be, and every T a generic method can be given here is a
        // machine word, so the one canonical copy serves all of them. That is
        // what the CLR does for reference types too.
        //
        // Without this the monomorphiser cloned List for a type argument named
        // "T" and produced a List$T whose every member mentioned a T nothing
        // declared -- five errors inside the standard library, pointing at
        // lines the author of the generic method never saw.
        //
        // Only as an ARGUMENT. A bare T stays a T, so the checker can still
        // infer it at the call site and give `Pick(a, b)` the type of a rather
        // than the type of anything.
        // A TYPE WITH NO ARGUMENTS -- most of them: int, string, Node -- is
        // copied as it is, without the argument walk below, which for it
        // made an empty list and asked it every question.
        if (r.Args.Count == 0)
        {
            if (r.ArrayRank == 1) ArrayIsASequence(r, new List<TypeRef>());
            // NOTHING TO SUBSTITUTE IS THE SAME REFERENCE. A type reference is
            // not written after the parser makes it, and nothing keys a table
            // by one, so every copy of a template may hold the template's own
            // `int` or `Expr`: a copy each was most of the half a million type
            // references a large unit held live.
            if (r.UseArgs is null) return r;
            return new TypeRef
            {
                Name = r.Name, ArrayRank = r.ArrayRank, Nullable = r.Nullable,
                UseArgs = r.UseArgs is null ? null : SubAll(r.UseArgs, map),
                ElementNullable = r.ElementNullable,
                InnerNullable = r.InnerNullable,
                PointerDepth = r.PointerDepth,
                CanonIndex = r.CanonIndex,
                Written = r.Written, Qualifier = r.Qualifier,
                Line = r.Line, Col = r.Col, AliasName = r.AliasName, AliasLevel = r.AliasLevel,
            };
        }

        List<TypeRef> args = SubAll(r.Args, map);

        // A TYPE ARGUMENT THAT IS STILL A METHOD'S TYPE PARAMETER IS LEFT
        // ALONE.
        //
        // `List<T>` inside `Where<T>` is not a request to specialise List for a
        // type called T -- there is no such type. It is a list of whatever T
        // turns out to be, and only the checker can find that out, at the call.
        // So the reference stays generic and the TEMPLATE stays in the unit for
        // it to name.
        //
        // This used to erase T to the canonical machine word, which compiled
        // one copy that served everything and lost the element type on the way
        // out: `Where` over a List<Node> handed back a list of `object`.
        // OPENNESS PROPAGATES THROUGH A COMPOSITE ARGUMENT. `List<(T,U)>`
        // inside Zip<T,U> is just as open as List<T>; eagerly instantiating the
        // outer List manufactures a tuple whose T and U are not in scope and
        // then repeats that error for every discovered specialisation.
        bool open = AnyMentionsMethodParameter(args);

        foreach (TypeRef a in args)
        {
            KeepTupleNames(a);
        }

        // AND THIS SHAPE'S OWN NAMES, against the arguments it ends up with.
        //
        // `List<(A First, B Second)>` inside Zip is substituted a piece at a
        // time: the tuple is rewritten first, and by the time the list's
        // argument list is walked the tuple has become a name with the brackets
        // swallowed. The names have to be written down HERE, where both halves
        // are still in hand -- otherwise a Zip of two ParamSymbols produced a
        // shape nobody had named, and `p.First` over it was told the tuple has
        // no such member.
        if (r.Name == TypeRef.Tuple && r.TupleNames is { Count: > 0 } spelt && !open)
        {
            TypeRef named = new()
            {
                Name = TypeRef.Tuple, TupleNames = new List<string>(spelt),
                Line = r.Line, Col = r.Col,
            };

            named.Arguments.AddRange(args);
            _tupleNamings.Add(named);
        }

        // AN ARRAY'S SEQUENCES OVER THE ARGUMENTS IT HAS NOW. The reference as
        // written names the template's own parameters: `KeyValuePair<TKey, TValue>[]`
        // in Dictionary<TKey, TValue>, copied for int and long, is an array of
        // KeyValuePair<int, long> -- asked with the written K and V, it made
        // IEnumerable<KeyValuePair<TKey, TValue>> for parameters no scope has.
        if (!open)
        {
            ArrayIsASequence(r, args);
        }

        string name = args.Count > 0 && !open ? Instantiate(r.Name, args, r) : r.Name;

        TypeRef made = new()
        {
            Name = name, ArrayRank = r.ArrayRank, Nullable = r.Nullable,
            // These annotations cross into the template's scope too, including
            // arguments already hidden inside a nested specialised type name.
            UseArgs = args.Count > 0 && name != r.Name ? QualifyAll(args)
                : r.UseArgs is null ? null : SubAll(r.UseArgs, map),
            ElementNullable = r.ElementNullable,
            InnerNullable = r.InnerNullable,
            PointerDepth = r.PointerDepth,
            // STILL THE PROGRAM'S, made into a copy's name (TypeRef.Written):
            // dropped, the binder took `ReadOnlySpan<byte> x` for a name the
            // compiler wrote and saw it in a file with no `using System;`,
            // where `ReadOnlySpan<byte>.Empty`, bound as an expression, was
            // refused. C# refuses both, written bare with no using; written
            // qualified, neither (Qualifier, below). A copy of a library
            // template's own body is the library's code, whatever this says
            // (BindingProgramCode).
            Written = r.Written, Qualifier = r.Qualifier,
            Line = r.Line, Col = r.Col,
        };
        made.MadeFor = r.MadeFor;
        // AND THE ALIAS IT WAS READ THROUGH (TypeRef.AliasName), which the
        // binder still weighs against a nearer name of its own.
        made.AliasName = r.AliasName;
        made.AliasLevel = r.AliasLevel;
        // AND WHAT IT WAS QUALIFIED WITH, which the copy's name drops
        // (GenericPath): `System.Collections.Generic.List<int>` needs no
        // using in C#, and the binder is told so (TypeRef.Qualifier).
        if (r.Written && name != r.Name) made.Qualifier = QualifierOf(r.Name);

        // A specialised name carries its arguments in the name, so the argument
        // list must not survive or the binder will look for a generic again.
        // An OPEN one keeps them, because looking for a generic is exactly
        // what the checker has to do with it.
        if (args.Count > 0 && name == r.Name)
        {
            made.Arguments.AddRange(args);
        }
        return made;
    }

    /// <summary>
    /// `T[]` IS AN `IEnumerable<T>`, which .NET says of every array and which
    /// nothing in a program has to write down. The interface is instantiated
    /// here for the element, so that an array passed to an operator declared
    /// over a sequence has a sequence to be: `args.Any(a => a.StartsWith("@"))`
    /// names no interface anywhere and needs one to exist.
    ///
    /// Only the interface, which is a descriptor and no code. What answers its
    /// members is the view the checker writes over the array itself.
    /// </summary>
    private void ArrayIsASequence(TypeRef r, List<TypeRef> args)
    {
        if (r.ArrayRank != 1 || r.Name.Length == 0 || _methodParams.Contains(r.Name))
        {
            return;
        }

        TypeRef element = new()
        {
            Name = r.Name, Arguments = args, Nullable = r.ElementNullable,
            PointerDepth = r.PointerDepth, TupleNames = r.TupleNames,
            Line = r.Line, Col = r.Col,
        };

        bool Open(TypeRef a)
            => (a.Args.Count == 0 && _methodParams.Contains(a.Name)) || a.Args.Any(Open);

        if (Open(element))
        {
            return;
        }

        // ONCE FOR EACH ARRAY WHERE IT IS READ. byte[] and string[] are
        // mentioned in nearly every member, and each mention qualified its
        // element and resolved the three names again, to find three
        // specialisations already made: 2.7% of a native self-compile. What
        // the names mean depends only on where they are read -- the scope,
        // the namespace, the file's usings, library code or not.
        string where = string.Concat(_scope, "\n", _inNamespace, _libraryCode ? "\nL\n" : "\nP\n", element.ToString());
        FileScope? usings = _usings;
        HashSet<string> seen;
        if (usings is null) seen = _sequencesSeenUnscoped;
        else if (!_sequencesSeen.TryGetValue(usings, out seen!)) _sequencesSeen[usings] = seen = new HashSet<string>(StringComparer.Ordinal);
        if (!seen.Add(where))
        {
            return;
        }

        foreach (string sequence in new[] { "IEnumerable", "IReadOnlyCollection", "IReadOnlyList" })
        {
            if (_generic.ContainsKey(Arity(sequence, 1)))
            {
                Instantiate(sequence, new List<TypeRef> { element }, r);
            }
        }
    }

    /// <summary>The arrays whose sequences have been asked for, by where they were read (ArrayIsASequence).</summary>
    private readonly Dictionary<FileScope, HashSet<string>> _sequencesSeen = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<string> _sequencesSeenUnscoped = new(StringComparer.Ordinal);

    /// <summary>
    /// Remembers what a tuple argument called its elements, before the name it
    /// is spliced into swallows the brackets.
    /// </summary>
    private void KeepTupleNames(TypeRef r)
    {
        if (r.Name == TypeRef.Tuple && r.TupleNames is { Count: > 0 })
        {
            _tupleNamings.Add(r);
        }

        foreach (TypeRef a in r.Args)
        {
            KeepTupleNames(a);
        }
    }

    private readonly List<TypeRef> _tupleNamings = new();

    private TypeDecl RewriteDecl(TypeDecl d, Dictionary<string, TypeRef> map, string name)
    {
        // WHERE THE NAMES IN THIS DECLARATION ARE BEING READ FROM, which is
        // what tells `List<Section>` inside ImageFile from `List<Section>`
        // inside Assembler. Restored on the way out; a rewrite of a nested type
        // happens inside a rewrite of the type that holds it.
        (string, string, FileScope?, bool) was = EnterScope(d);

        try
        {
            return RewriteDeclIn(d, map, name);
        }
        finally
        {
            LeaveScope(was);
        }
    }

    /// <summary>Reads names from where this declaration was written, answering where they were read from before.</summary>
    private (string Scope, string Namespace, FileScope? Usings, bool Library) EnterScope(TypeDecl d)
    {
        (string, string, FileScope?, bool) was = (_scope, _inNamespace, _usings, _libraryCode);

        LeaveScope(ScopeOf(d));
        return was;
    }

    /// <summary>Where the names written in a declaration are read from.</summary>
    private static (string Scope, string Namespace, FileScope? Usings, bool Library) ScopeOf(TypeDecl d)
        => (d.Outer is null ? d.Name : d.Outer + "." + d.Name, d.Namespace, d.Scope, Binder.ClassLibrarySide(d));

    /// <summary>Reads names from where these say, again: the way out of EnterScope, and the way into a saved scope.</summary>
    private void LeaveScope((string Scope, string Namespace, FileScope? Usings, bool Library) was)
    {
        _scope = was.Scope;
        _inNamespace = was.Namespace;
        _usings = was.Usings;
        _libraryCode = was.Library;
    }

    private TypeDecl RewriteDeclIn(TypeDecl d, Dictionary<string, TypeRef> map, string name)
    {
        // EXTERNAL AND ITS SLOT SURVIVE THE COPY.
        //
        // Losing them turns a declaration that came from a library's header
        // into one this compilation is expected to have compiled itself -- so
        // every call to it is emitted as a local label, and the linker says
        // that label was never defined. `String.Concat` is the one that shows
        // it first, because everything calls it.
        //
        // It was invisible for as long as headers carried no generics: with
        // none, Expand returns the unit untouched and this copy never runs. The
        // moment a header carried a template, every consumer of that library
        // went down this path and lost the marking on EVERY type in it.
        //
        // A specialisation is a different matter and is handled by the caller:
        // it is compiled HERE, into whoever asked for it, so it is not external
        // even though its template was.
        TypeDecl made = new()
        {
            Kind = d.Kind, Name = name, Mods = d.Mods, Line = d.Line, Col = d.Col, File = d.File,
            SourcePath = d.SourcePath,
            LocalOnly = d.LocalOnly,
            IsDelegate = d.IsDelegate,
            MemberwiseCopied = d.MemberwiseCopied,
            InitialisersPlaced = d.InitialisersPlaced,
            FromLibrary = d.FromLibrary,
            MovedAside = d.MovedAside,
            External = d.External && d.TypeParams.Count == 0,

            // A SPECIALISATION IS COMPILED WHERE IT IS ASKED FOR, for the
            // reason the External line above gives: the library holds the
            // template, and the instantiation belongs to whoever wanted it.
            // Which also keeps the libraries in layers -- `List<FileStream>`
            // emitted beside List would make the collections library depend
            // on the file system's.
            Elsewhere = d.Elsewhere && d.TypeParams.Count == 0,
            SignatureOnly = d.SignatureOnly && d.TypeParams.Count == 0,
            LibSlot = d.LibSlot,

            // WHAT IT WAS MADE FROM SURVIVES BEING COPIED AGAIN.
            //
            // A specialisation passes through here on every round after the one
            // that made it, and losing its template made the copy a type with a
            // curious name and no history -- so `IReadOnlyList$Node` stopped
            // being an IReadOnlyList of Node, and an array could not be one.
            Canon = d.Canon,
            CanonMadeWritten = d.CanonMadeWritten,
            CanonMade = d.CanonMade,
            Specialised = d.Specialised,
            Template = d.Template,
            TemplateParams = d.TemplateParams,
            IndexedTemplate = d.IndexedTemplate,

            // AND WHERE IT WAS WRITTEN. A nested type's copy is still nested,
            // and losing that makes `Outer.Inner` stop resolving the moment the
            // outer type is generic; the namespace and the file's using
            // directives are the same promise about a wider scope.
            Outer = d.Outer,
            Namespace = d.Namespace,
            Scope = d.Scope,
        };

        if (d.TemplateArgs.Count > 0) made.WritableTemplateArgs.AddRange(d.TemplateArgs);

        foreach (TypeRef b in d.Bases)
        {
            made.WritableBases.Add(Sub(b, map));
        }

        if (d.Attributes.Count > 0) made.WritableAttributes.AddRange(d.Attributes);
        if (d.AttributeParts.Count > 0) made.WritableAttributeParts.AddRange(d.AttributeParts);

        foreach (EnumMember em in d.EnumMembers)
        {
            EnumMember copy = new() { Name = em.Name, Value = em.Value, Line = em.Line, Col = em.Col };

            if (em.Attributes.Count > 0) copy.WritableAttributes.AddRange(em.Attributes);
            made.WritableEnumMembers.Add(copy);
        }

        // A COPY WHOSE MEMBERS ARE STILL TO BE MADE STAYS ONE. A deferred
        // specialisation passes through every later round of expansion as
        // the declaration it is, and its members, made by the monomorphiser
        // that deferred them, are the ones that would have been copied here.
        // Once they have been made it is copied as any other declaration.
        if (d.MembersPending)
        {
            made.DeferMembersAs(d);
            made.Watch = d.Watch;
            return made;
        }

        // Asked before the members are read, which clears it.
        bool later = ImportedLater(d, map);
        // A copy's members are read to copy them, not by the unit: quietly,
        // and the copy watched as its original was (MemberWatch).
        using (MemberWatch.Within(d.Watch)) RewriteMembers(d, d.Members, map, name, made.Members);
        if (later) DeferImported(made, d.ReadAgain!, name, ScopeOf(d));
        made.Watch = d.Watch;
        return made;
    }

    /// <summary>
    /// WHETHER AN IMPORTED DECLARATION'S MEMBERS ARE DROPPED ONCE REWRITTEN
    /// and made again on first use (DeferImported): one the index says can be
    /// read again (IndexedDeclarations.ReadLater), that nothing has looked at
    /// since -- so reading it again gives exactly what is being rewritten --
    /// copied as itself rather than as a template's copy. Not one whose name
    /// another declaration of the unit has too: the binder moves such a one
    /// into System, or adds it to the prelude's type of its name, there and
    /// then. IN A LIBRARY TOO, even one that publishes everything it holds:
    /// what it holds of an imported type is the declaration, its code being
    /// another unit's (Lowering.Run passes over a type from elsewhere with no
    /// implementation of its own here), so nothing of it is published.
    /// </summary>
    private bool ImportedLater(TypeDecl d, Dictionary<string, TypeRef> map)
        => d.UntouchedSinceRead && map.Count == 0 && !_sharedNames.Contains(d.Name);

    /// <summary>The simple names more than one declaration of the unit has (ImportedLater).</summary>
    private readonly HashSet<string> _sharedNames = new(StringComparer.Ordinal);

    /// <summary>
    /// How many imported declarations had their members dropped once
    /// rewritten (DeferImported), and how many members were read and made
    /// for them again because something asked: printed with the declaration
    /// statistics.
    /// </summary>
    public static long DeferredImports => System.Threading.Interlocked.Read(ref Corsac.UnitScope.Current.DeferredImports);
    public static long ImportedMembersMadeLater => System.Threading.Interlocked.Read(ref Corsac.UnitScope.Current.ImportedMembersMadeLater);

    /// <summary>
    /// AN IMPORTED DECLARATION'S MEMBERS, DROPPED NOW AND MADE ON FIRST USE.
    /// A unit loads every declaration its signatures reach and asks for the
    /// members of few of them; until now each was copied, round after round,
    /// and its fields, methods and properties declared, initialisers and
    /// accessors and all. The rewrite just done is what claimed every
    /// specialisation they name, so the unit declares the types it always
    /// did; what is dropped is only the copy, made again -- read from the
    /// record (TypeDecl.ReadAgain) and rewritten by this monomorphiser, as
    /// here -- when the binder first asks (Binder.DeclareMembersNow).
    ///
    /// What binding needs of it before then is kept: every name its members
    /// can be declared under, for a lookup that cannot find one there
    /// (TypeSymbol.MayHave), and every type their signatures name, which
    /// binding resolves where it would have declared them
    /// (TypeDecl.SignatureTypes).
    /// </summary>
    private void DeferImported(TypeDecl made, Func<List<MemberDecl>> read, string name,
                               (string Scope, string Namespace, FileScope? Usings, bool Library) scope)
    {
        HashSet<string> names = MemberNames(made.Members);
        TypeRef[] signatures = SignatureTypes(made.Members);
        made.DeferMembers(asking => MakeImported(asking, read, name, scope), names, signatures);
        System.Threading.Interlocked.Increment(ref Corsac.UnitScope.Current.DeferredImports);
    }

    /// <summary>
    /// Every type a list of members' signatures names, in the order the
    /// binder resolves them (Binder.DeclareMembersIn) and once each: a field's
    /// type, a property's and its indexer's parameters', a method's result
    /// and its parameters'. A constant's too, which the binder resolves when
    /// it evaluates it. Once each by what it spells and everything the
    /// spelling leaves out, so that `int` and `List$Token` written in fifty
    /// signatures are kept once, and two references that could resolve apart
    /// are both kept.
    /// </summary>
    private static TypeRef[] SignatureTypes(List<MemberDecl> members)
    {
        List<TypeRef> found = new();
        HashSet<string> seen = new(StringComparer.Ordinal);
        void Add(TypeRef? r)
        {
            if (r is not null && seen.Add(Spelling(r))) found.Add(r);
        }
        foreach (MemberDecl m in members)
        {
            switch (m)
            {
                case FieldDecl f:
                    Add(f.Type);
                    break;
                case PropertyDecl p:
                    Add(p.Type);
                    foreach (Param ip in p.Params) Add(ip.Type);
                    break;
                case MethodDecl md:
                    if (!md.IsCtor) Add(md.Returns);
                    foreach (Param p in md.Params) Add(p.Type);
                    break;
            }
        }
        return found.ToArray();
    }

    /// <summary>
    /// A type reference spelt with everything resolving it reads: its name,
    /// its arguments and its use-site arguments, its ranks, stars and marks,
    /// a tuple's element names, and which shared argument it stands for.
    /// </summary>
    private static string Spelling(TypeRef r)
    {
        System.Text.StringBuilder s = new();
        void Spell(TypeRef t)
        {
            s.Append(t.Name).Append('|').Append(t.ArrayRank).Append(',').Append(t.PointerDepth).Append(',')
             .Append(t.Nullable ? '?' : '-').Append(t.ElementNullable ? '?' : '-').Append(',').Append(t.InnerNullable)
             .Append(',').Append(t.CanonIndex);
            if (t.MadeFor is { } madeFor) s.Append('{').Append(madeFor).Append('}');
            if (t.TupleNames is { } names) s.Append('(').Append(string.Join(",", names)).Append(')');
            s.Append('<');
            foreach (TypeRef a in t.Args) Spell(a);
            s.Append('>');
            if (t.UseArgs is { } uses)
            {
                s.Append('[');
                foreach (TypeRef a in uses) Spell(a);
                s.Append(']');
            }
            s.Append(';');
        }
        Spell(r);
        return s.ToString();
    }

    /// <summary>
    /// An imported declaration's members, made now: read from its record
    /// again and rewritten as DeferImported's rewrite rewrote them, by this
    /// monomorphiser, from where the declaration was written, as a
    /// declaration of its own is copied in a round (Run). The same checks as
    /// a specialisation's (MakeMembers): anything new queued, demanded or
    /// reported means the members were not made as they were the first time,
    /// which is a fault in the compiler and is said so.
    /// </summary>
    private List<MemberDecl> MakeImported(TypeDecl asking, Func<List<MemberDecl>> read, string name,
                                          (string Scope, string Namespace, FileScope? Usings, bool Library) scope)
    {
        int errors = _errors.Count;
        bool demanded = _templateBatch.Any;
        List<MemberDecl> members = read();
        List<MemberDecl> made = new(members.Count);

        _structParams.Clear();
        _paramInfo.Clear();
        _bodiesElsewhere = false;
        _canonParams = null;
        _canonMade = null;
        (string, string, FileScope?, bool) was = (_scope, _inNamespace, _usings, _libraryCode);
        LeaveScope(scope);
        try
        {
            RewriteMembers(asking, members, new Dictionary<string, TypeRef>(StringComparer.Ordinal), name, made);
        }
        finally
        {
            LeaveScope(was);
            _settled.Clear();
            _tupleNamings.Clear();
        }

        if (_pending.Count > 0 || _errors.Count != errors || _templateBatch.Any != demanded)
        {
            throw new InvalidOperationException(
                $"the members of '{name}', read again when first asked for, named a type, a declaration or a mistake "
                + "their first reading did not: deferred members must be made exactly as they were");
        }
        System.Threading.Interlocked.Add(ref Corsac.UnitScope.Current.ImportedMembersMadeLater, made.Count);
        return made;
    }

    /// <summary>A declaration's members -- these, of it -- rewritten with this map, in order, into a list.</summary>
    private void RewriteMembers(TypeDecl d, List<MemberDecl> members, Dictionary<string, TypeRef> map, string name, List<MemberDecl> into)
    {
        // NUMBERED AS WE GO, so a specialisation can find the same member of the
        // canonical copy. Both are clones of this list in this order, so the
        // index is the only identity that survives substitution -- the name
        // does not, once overloads mangle by their argument types.
        string wasNamespace = _inNamespace;
        FileScope? wasUsings = _usings;

        for (int i = 0; i < members.Count; i++)
        {
            // EACH MEMBER'S OWN FILE, because a partial class is written across
            // several of them and each brought its own using directives. This
            // compiler's own Lowering is eleven files, six of which say `using
            // Block = Corsac.Lang.Ir.Block` and five of which do not.
            if (members[i].Scope != null)
            {
                _inNamespace = members[i].Namespace;
                _usings = members[i].Scope;
            }

            // A MEMBER THIS UNIT'S LAST EXPANSION ALREADY REWROTE, and nothing
            // has changed since, rewrites to itself: every name in it already
            // names the specialisation it means. Each round copied the whole
            // unit's bodies all the same, node for node -- the largest run of
            // allocation in a compile. Passed through instead, it keeps its
            // nodes, and what the last binding left on them is told apart by
            // its generation (ExprTypes, NodeBinding). Changed is Fresh: a
            // copy just made of a generic method (Frontend.Specialise), and a
            // body whose calls were pointed at one (Frontend.Unsettled).
            bool unit = _rewritingUnit && map.Count == 0 && d.TypeParams.Count == 0 && !_bodiesElsewhere && _canonParams is null;
            MemberDecl copy;
            if (unit && members[i].Expanded && !members[i].Fresh)
            {
                copy = members[i];
            }
            else
            {
                // A STATIC MEMBER TOO, but a constructor: it is handed its
                // instantiation's context as a hidden `this` (Binder.
                // ContextStatic, Lowering.HasThis), so `new Wrap<T>()` and
                // `(T)o` in Wrap<T>.Of ask what T is, as instance code does.
                // Not an async method's, whose state machine has no place for
                // the context: it keeps the copy over object's answers, as
                // every static did. An iterator's machine keeps it as an
                // instance iterator's keeps its receiver.
                // A SHARED STRUCT'S MEMBERS, static or not, constructors too, are
                // handed their instantiation's context (Binder.StructContext):
                // but an iterator or an async member, whose machine keeps a
                // copy of the struct and no context, keeps the copy over
                // object's answers, as every one did.
                bool machine = members[i] is MethodDecl { Body.Iterator: true } or PropertyDecl { Getter.Iterator: true }
                    || members[i] is MethodDecl asyncMember && asyncMember.Mods.HasFlag(Mods.Async);
                _canonSelf = _canonParams is not null
                    && (d.Kind == TypeKind.Struct ? !machine
                        : !members[i].Mods.HasFlag(Mods.Static)
                        || members[i] is MethodDecl { IsCtor: false } staticMethod && !staticMethod.Mods.HasFlag(Mods.Async)
                        || members[i] is PropertyDecl);
                _canonMarked = false;
                try { copy = RewriteMember(members[i], map, name); }
                finally { _canonSelf = false; }
                copy.ReadsTypeArguments = _canonMarked || members[i].ReadsTypeArguments;
            }

            copy.Scope = members[i].Scope;
            copy.Made = members[i].Made;
            copy.OwnedImplementation = d.TypeParams.Count != 0 ? true : members[i].OwnedImplementation;
            copy.Namespace = members[i].Namespace;
            copy.TemplateIndex = i;

            // AND WHICH FILE IT CAME FROM, which every clone above forgets
            // because it builds a fresh node and File is not in the initialiser
            // of any of them.
            //
            // Silent and total when it is missing: an intrinsic is a method
            // DECLARED IN THE PRELUDE, so a prelude method whose file has been
            // forgotten is not an intrinsic any more. Sys.Print became an
            // ordinary call to a stub whose body does nothing, and the machine
            // ran, halted cleanly and said not one word.
            copy.File = members[i].File;
            copy.Expanded = unit;
            into.Add(copy);
            _inNamespace = wasNamespace;
            _usings = wasUsings;
        }
    }

    /// <summary>
    /// Whether the declaration being copied is a word-shaped specialisation,
    /// whose bodies live in the canonical copy. Its bodies are copied as the
    /// empty markers the parser leaves for a skipped body, so every "has a
    /// body" question still has its answer. A generic method's body is kept:
    /// it is the template that method is specialised from, per call.
    /// </summary>
    private bool _bodiesElsewhere;

    private bool _rewritingUnit;

    private Block? Body(Block? body, Dictionary<string, TypeRef> map, bool template = false)
        => body is null ? null
         : _bodiesElsewhere && !template ? new Block { Line = body.Line, Col = body.Col }
         : (Block)Rewrite(body, map);

    private MemberDecl RewriteMember(MemberDecl m, Dictionary<string, TypeRef> map, string owner)
    {
        switch (m)
        {
            case FieldDecl f:
            {
                FieldDecl copy = new()
                {
                    Name = f.Name, Mods = f.Mods, Type = Sub(f.Type, map), IsEvent = f.IsEvent,
                    Init = f.Init is null ? null : Rewrite(f.Init, map),
                    DeclaredInit = f.DeclaredInit is null ? null : Rewrite(f.DeclaredInit, map),
                    StaticData = f.StaticData,
                    StaticConstant = f.StaticConstant,
                    // A candidate for the link to lay down made, as its step says (Lto.Preinit).
                    Preinit = f.Preinit,
                    VtableSlotHint = f.VtableSlotHint,
                    FixedSize = f.FixedSize,
                    Line = f.Line, Col = f.Col, NameLine = f.NameLine, NameCol = f.NameCol,
                };

                if (f.Attributes.Count > 0) copy.WritableAttributes.AddRange(f.Attributes);
                return copy;
            }

            case PropertyDecl p:
            {
                PropertyDecl copy = new()
                {
                    Name = p.Name, Mods = p.Mods, Type = Sub(p.Type, map),
                    Getter = Body(p.Getter, map),
                    Setter = Body(p.Setter, map),
                    Auto = p.Auto, HasSetter = p.HasSetter, GetMods = p.GetMods, SetMods = p.SetMods,
                    Init = p.Init is null ? null : Rewrite(p.Init, map),
                    VtableSlotHint = p.VtableSlotHint,
                    ExplicitInterface = p.ExplicitInterface,
                    ExplicitInterfaceArgs = p.ExplicitInterfaceArgs?.Select(a => Sub(a, map)).ToList(),
                    Line = p.Line, Col = p.Col, NameLine = p.NameLine, NameCol = p.NameCol,
                };

                // AN INDEXER'S PARAMETERS, substituted like any other type.
                //
                // Dropping them is silent in a particular way: the accessors
                // are still synthesised, but with no parameters -- so the body
                // that reads `key` reports that key is not declared, in a
                // library file the author did not touch. Same shape as the
                // object-initialiser copy above it; every field added to a
                // declaration has to be added here too.
                foreach (Param ip in p.Params)
                {
                    copy.WritableParams.Add(new Param
                    {
                        Name = ip.Name, Type = Sub(ip.Type, map),
                        IsRef = ip.IsRef, IsOut = ip.IsOut, IsReadOnlyRef = ip.IsReadOnlyRef, IsScoped = ip.IsScoped,
                        NotNullWhen = ip.NotNullWhen, MaybeNull = ip.MaybeNull, NotNull = ip.NotNull, Caller = ip.Caller, CallerArgument = ip.CallerArgument, MarshalAs = ip.MarshalAs,
                        Line = ip.Line, Col = ip.Col, NameLine = ip.NameLine, NameCol = ip.NameCol,
                    });
                }
                return copy;
            }

            case MethodDecl md:
            {
                // In scope for the signature AND the body, because `List<T>`
                // can appear in either and means the same thing in both.
                foreach (TypeParam tp in md.TypeParams)
                {
                    _methodParams.Add(tp.Name);
                    _methodParamInfo[tp.Name] = tp;
                }
                // ITS VALUES OF A TYPE PARAMETER, the parameters declared `T x`:
                // a member read through one is read as T's constraint has it
                // (MemberExpr.ThroughTypeParameter), locals added as met.
                _typeParameterValues = new HashSet<string>(md.Params.Where(p => Bare(p.Type, map)).Select(p => p.Name), StringComparer.Ordinal);

                MethodDecl made = new()
                {
                    // A constructor is named for its type, so a specialisation
                    // renames its constructors too or they stop being ones.
                    Name = md.IsCtor ? owner : md.Name,
                    Mods = md.Mods,
                    NameLine = md.NameLine, NameCol = md.NameCol,
                    Returns = md.Returns is null ? null : Sub(md.Returns, map),
                    IsCtor = md.IsCtor,
                    Body = Body(md.Body, map, template: md.TypeParams.Count > 0),
                    Init = md.Init is null ? null : RewriteCtorInit(md.Init, map),
                    VtableSlotHint = md.VtableSlotHint,
                    NotNullIfNotNull = md.NotNullIfNotNull,
                    ExplicitInterface = md.ExplicitInterface,
                    ExplicitInterfaceArgs = md.ExplicitInterfaceArgs?.Select(a => Sub(a, map)).ToList(),
                    // A shared method copy's dictionary, made again in a later round.
                    CopyNeeds = md.CopyNeeds, CopyParams = md.CopyParams,
                    // A static's step, made again in every round with what it is for (Lto.Preinit).
                    PreinitField = md.PreinitField,
                    Line = md.Line, Col = md.Col,
                };

                // A METHOD'S OWN TYPE PARAMETERS SURVIVE THE CLONE. They belong
                // to the method, not to the class being specialised, so
                // substituting the class's map leaves them untouched -- but
                // dropping them makes the copy's signature name a type nothing
                // declares, and every generic method in the image then reports
                // that its own T is not a known type.
                if (md.TypeParams.Count > 0) made.WritableTypeParams.AddRange(md.TypeParams);
                // And its attributes: [DoesNotReturn] is read off the
                // declaration by the checker (Binder.NeverReturns,
                // Binder.CheckDoesNotReturn).
                if (md.Attributes.Count > 0) made.WritableAttributes.AddRange(md.Attributes);

                foreach (Param p in md.Params)
                {
                    made.WritableParams.Add(new Param
                    {
                        Name = p.Name, Type = Sub(p.Type, map), IsRef = p.IsRef, IsOut = p.IsOut,
                        IsReadOnlyRef = p.IsReadOnlyRef, IsParams = p.IsParams, IsThis = p.IsThis, IsScoped = p.IsScoped,
                        NotNullWhen = p.NotNullWhen, MaybeNull = p.MaybeNull, NotNull = p.NotNull, Caller = p.Caller, CallerArgument = p.CallerArgument, MarshalAs = p.MarshalAs,
                        Default = p.Default is null ? null : Rewrite(p.Default, map),
                        Line = p.Line, Col = p.Col, NameLine = p.NameLine, NameCol = p.NameCol,
                    });
                }

                foreach (TypeParam tp in md.TypeParams)
                {
                    _methodParams.Remove(tp.Name);
                    _methodParamInfo.Remove(tp.Name);
                }

                // WHOSE CODE IT IS SURVIVES THE CLONE. A consumer's own copy
                // of a library's generic method is local however many rounds
                // of rewriting it passes through; dropped here, the flag held
                // for exactly one round and the call went back to being an
                // import of a symbol nothing provides.
                made.LocalCopy = md.LocalCopy;
                made.OwnCode = md.OwnCode;
                made.CanonMachineSlot = md.CanonMachineSlot;
                CanonMachine(made, md);
                made.CanonTaskSlot = md.CanonTaskSlot;
                CanonTask(made, md, map);
                made.MachineNeed = md.MachineNeed;
                made.TaskNeed = md.TaskNeed;
                made.Fresh = md.Fresh;
                made.AutoAccessor = md.AutoAccessor;
                made.PartialWithoutBody = md.PartialWithoutBody;
                made.File = md.File;
                made.TemplateIndex = md.TemplateIndex;
                // What its text says of it and where it ends, read off the
                // template's text and the same for every copy
                // (MethodDecl.NeverReturnsByText, Binder.CheckDoesNotReturn).
                made.NeverReturnsByText = md.NeverReturnsByText;
                made.End = md.End;

                // A HOISTED GENERIC LOCAL FUNCTION stays one: its written
                // name, the names it calls by, and how many of its parameters
                // are the variables it captured.
                made.HoistedName = md.HoistedName;
                made.StaticExtensionOf = md.StaticExtensionOf;
                made.CarriedTypeParams = md.CarriedTypeParams;
                if (md.LocalGenerics.Count > 0) made.WritableLocalGenerics.AddRange(md.LocalGenerics);
                made.Captures = md.Captures;
                made.HoistedIn = md.HoistedIn;
                foreach ((string written, string now) in md.Rehosted) made.WritableRehosted[written] = now;

                return made;
            }

            default:
                return m;
        }
    }

    private CtorInit RewriteCtorInit(CtorInit init, Dictionary<string, TypeRef> map)
    {
        CtorInit made = new() { IsThis = init.IsThis, Spans = init.Spans, Source = init.Source, Line = init.Line, Col = init.Col };

        foreach (Expr a in init.Args)
        {
            made.Args.Add(Rewrite(a, map));
        }
        if (init.ArgNames.Count > 0) made.WritableArgNames.AddRange(init.ArgNames);
        if (init.ArgumentOrder.Count > 0) made.WritableArgumentOrder.AddRange(init.ArgumentOrder);
        return made;
    }

    /// <summary>
    /// A copy of a statement with the type arguments put in, KEEPING THE FILE
    /// it was written in.
    ///
    /// Every case below builds a fresh node and gives it the line and column
    /// of the original; the file is set in one place instead, because a line
    /// number without its file sends the reader to that line of whichever
    /// source came first on the command line -- which is how an error in
    /// Dynamic.cs was reported against Driver.cs.
    /// </summary>
    private Stmt Rewrite(Stmt s, Dictionary<string, TypeRef> map)
    {
        Stmt made = RewriteStmt(s, map);

        if (made.File.Length == 0)
        {
            made.File = s.File;
        }
        return made;
    }

    private Stmt RewriteStmt(Stmt s, Dictionary<string, TypeRef> map)
    {
        switch (s)
        {
            case Block b:
            {
                Block made = new() { Line = b.Line, Col = b.Col, ArithmeticContext = b.ArithmeticContext, Iterator = b.Iterator, FieldInitialiser = b.FieldInitialiser };
                if (b.GenericLocals.Count > 0) made.WritableGenericLocals.AddRange(b.GenericLocals);

                foreach (Stmt inner in b.Statements)
                {
                    made.WritableStatements.Add(Rewrite(inner, map));
                }
                return made;
            }

            case LocalDecl d:
            {
                if (d.Type is not null && Bare(d.Type, map)) _typeParameterValues?.Add(d.Name);
                LocalDecl made = new()
                {
                    Type = d.Type is null ? null : Sub(d.Type, map), Name = d.Name,
                    Init = d.Init is null ? null : Rewrite(d.Init, map),
                    LocalFunction = d.LocalFunction,
                    // A COPY OF A `const` IS STILL A const. Losing it made the
                    // local a variable, and `r is Bx or Bp` -- a pattern over
                    // two of them -- then read the names as types nobody
                    // declared.
                    IsConst = d.IsConst,
                    IsRef = d.IsRef, IsReadOnlyRef = d.IsReadOnlyRef, IsScoped = d.IsScoped,
                    Line = d.Line, Col = d.Col,
                };

                // AND THE OTHERS DECLARED WITH IT. A copy that lost them is a
                // method whose second and third variables were never declared.
                foreach (LocalDecl also in d.Also)
                {
                    made.Also.Add((LocalDecl)Rewrite(also, map));
                }
                return made;
            }

            case ExprStmt e:
                return new ExprStmt { Expr = Rewrite(e.Expr, map), Line = e.Line, Col = e.Col };

            case IfStmt i:
                return new IfStmt
                {
                    Cond = Rewrite(i.Cond, map), Then = Rewrite(i.Then, map),
                    Else = i.Else is null ? null : Rewrite(i.Else, map),
                    Line = i.Line, Col = i.Col,
                };

            case WhileStmt w:
                return new WhileStmt { Cond = Rewrite(w.Cond, map), Body = Rewrite(w.Body, map), Line = w.Line, Col = w.Col };

            case DoStmt d2:
                return new DoStmt { Cond = Rewrite(d2.Cond, map), Body = Rewrite(d2.Body, map), Line = d2.Line, Col = d2.Col };

            case ForStmt f:
            {
                ForStmt made = new()
                {
                    Init = f.Init is null ? null : Rewrite(f.Init, map),
                    Cond = f.Cond is null ? null : Rewrite(f.Cond, map),
                    Body = Rewrite(f.Body, map), Line = f.Line, Col = f.Col,
                };

                foreach (Expr step in f.Step)
                {
                    made.Step.Add(Rewrite(step, map));
                }
                return made;
            }

            case ForeachStmt fe:
            {
                ForeachStmt made = new()
                {
                    Type = fe.Type is null ? null : Sub(fe.Type, map), Name = fe.Name,
                    Sequence = Rewrite(fe.Sequence, map), Body = Rewrite(fe.Body, map),
                    Async = fe.Async, Line = fe.Line, Col = fe.Col,
                };

                // AND THE NAMES A DECONSTRUCTING LOOP BINDS. A copy that lost
                // them is a loop that binds nothing and whose body cannot see
                // what it was written to see.
                if (fe.Bindings is { } bound)
                {
                    made.Bindings = CopyBindings(bound, map);
                }
                return made;
            }

            case ReturnStmt r:
                return new ReturnStmt { Value = r.Value is null ? null : Rewrite(r.Value, map), Line = r.Line, Col = r.Col };

            case YieldStmt y:
                return new YieldStmt { Value = y.Value is null ? null : Rewrite(y.Value, map), Line = y.Line, Col = y.Col };

            case ThrowStmt t:
                return new ThrowStmt { Value = Rewrite(t.Value, map), IsRethrow = t.IsRethrow, Line = t.Line, Col = t.Col };

            // A COPY OF ITS OWN, as every statement here: each copy is bound
            // for itself, its names to that copy's locals (Binder.CheckAsm).
            case AsmStmt asm:
                return new AsmStmt
                {
                    Body = asm.Body, BodyLine = asm.BodyLine, Line = asm.Line, Col = asm.Col,
                    Names = asm.Names.Select(n => new NameExpr { Name = n.Name, Line = n.Line, Col = n.Col }).ToList(),
                };

            case BreakStmt:
                return new BreakStmt { Line = s.Line, Col = s.Col };

            case ContinueStmt:
                return new ContinueStmt { Line = s.Line, Col = s.Col };

            case GotoStmt g:
                return new GotoStmt { Label = g.Label, Line = g.Line, Col = g.Col };

            case LabeledStmt l:
                return new LabeledStmt { Label = l.Label, Body = Rewrite(l.Body, map), Line = l.Line, Col = l.Col };

            case GotoCaseStmt g:
                return new GotoCaseStmt
                {
                    Value = g.Value is null ? null : Rewrite(g.Value, map),
                    IsDefault = g.IsDefault, Line = g.Line, Col = g.Col,
                };

            case SwitchStmt sw:
            {
                SwitchStmt made = new() { Subject = Rewrite(sw.Subject, map), Line = sw.Line, Col = sw.Col };

                foreach (SwitchCase c in sw.Cases)
                {
                    // ONE FIELD TO COPY, which is the point of a case label
                    // being one expression.
                    //
                    // This was six -- Value, Type, Binding, Property, Accepts
                    // and When -- and it lost two of them at different times.
                    // First the pattern: rebuilt from Value alone, the switch
                    // compiled as though every label were a constant and the
                    // name the pattern introduced was reported as undeclared, in
                    // the body of a method the author never asked to be copied.
                    // Then the guard, which arrived later than the comment
                    // warning about exactly this and was not added to the list:
                    // it vanished silently, so the label matched
                    // unconditionally and a guarded case and the unguarded one
                    // below it both answered the same.
                    //
                    // A copy that forgets a field cannot complain, and neither
                    // of those did. The fix that lasts is not remembering
                    // harder -- it is having one field.
                    SwitchCase madeCase = new()
                    {
                        Pattern = c.Pattern is null ? null : Rewrite(c.Pattern, map),
                        Line = c.Line, Col = c.Col,
                    };

                    foreach (Stmt body in c.Body)
                    {
                        madeCase.Body.Add(Rewrite(body, map));
                    }
                    made.Cases.Add(madeCase);
                }
                return made;
            }

            case TryStmt tr:
            {
                TryStmt made = new()
                {
                    Body = (Block)Rewrite(tr.Body, map),
                    Finally = tr.Finally is null ? null : (Block)Rewrite(tr.Finally, map),
                    Line = tr.Line, Col = tr.Col,
                };

                foreach (CatchClause c in tr.Catches)
                {
                    CatchClause caught = new CatchClause
                    {
                        Type = c.Type is null ? null : Sub(c.Type, map), Name = c.Name,

                        // AND THE FILTER. The switch guard was dropped by the
                        // equivalent copy a few cases up and matched
                        // unconditionally as a result; this is the same trap
                        // one statement over.
                        When = c.When is null ? null : Rewrite(c.When, map),
                        Body = (Block)Rewrite(c.Body, map), Line = c.Line, Col = c.Col,
                    };
                    // `catch (GenEx<T>)` IN A SHARED COPY is a test of the
                    // object thrown, as `is GenEx<T>` is: of what that type is
                    // for the object the copy runs for (CanonTested), or in a
                    // shared method copy for what its type arguments are at
                    // this call (Shaped). Over the machine word it is
                    // GenEx<__canon>, which nothing thrown is.
                    if (c.Type is { } written && (c.CanonSlot >= 0 || c.ShapeArgs is not null || written.Args.Count > 0))
                    {
                        Shaped(caught, c, written, map);
                        CanonTested(caught, c, written);
                    }
                    made.Catches.Add(caught);
                }
                return made;
            }

            // TAKING A VALUE APART NAMES TYPES TOO. `(Block b, List<VReg> held,
            // bool done) = walk.Pop();` declares three locals, and a copy that
            // left their types as written left `List<VReg>` naming the
            // TEMPLATE -- which converts to nothing, because the value coming
            // out of the tuple is a specialisation of it.
            case DeconstructStmt taken:
            {
                DeconstructStmt made = new()
                {
                    Value = Rewrite(taken.Value, map), Line = taken.Line, Col = taken.Col,
                };

                made.Names.AddRange(CopyBindings(taken.Names, map));
                return made;
            }

            default:
                return s;
        }
    }

    /// <summary>
    /// One pair of initialiser braces, copied element for element.
    ///
    /// Dropping any of it is silent in the worst way: the clone is a perfectly
    /// good `new T(...)` with nothing set, so nothing fails to compile and the
    /// object comes out holding whatever its constructor left.
    /// </summary>
    private void CopyInitBody(InitBody from, InitBody to, Dictionary<string, TypeRef> map)
    {
        foreach (InitAssign init in from.Inits)
        {
            InitBody? nested = null;

            if (init.Nested is InitBody inner)
            {
                nested = new InitBody { Line = inner.Line, Col = inner.Col };
                CopyInitBody(inner, nested, map);
            }

            to.WritableInits.Add(new InitAssign
            {
                Name = init.Name,
                Value = init.Value is null ? null : Rewrite(init.Value, map),
                Nested = nested,
                Line = init.Line, Col = init.Col,
            });
        }

        foreach (InitAdd add in from.Adds)
        {
            InitAdd copy = new() { Spread = add.Spread, Line = add.Line, Col = add.Col };

            foreach (Expr one in add.Args)
            {
                copy.Args.Add(Rewrite(one, map));
            }

            to.WritableAdds.Add(copy);
        }

        foreach (InitIndex one in from.Indexes)
        {
            InitIndex copy = new()
            {
                Value = Rewrite(one.Value, map), Line = one.Line, Col = one.Col,
            };

            foreach (Expr key in one.Args)
            {
                copy.Args.Add(Rewrite(key, map));
            }

            to.WritableIndexes.Add(copy);
        }
    }

    /// <summary>
    /// The names a deconstruction binds, copied with the lists inside them: a
    /// copy that lost a nested target is a loop whose body cannot see half of
    /// what it was written to see.
    /// </summary>
    private List<Binding> CopyBindings(List<Binding> from, Dictionary<string, TypeRef> map)
    {
        List<Binding> made = new(from.Count);
        foreach (Binding b in from)
        {
            made.Add(new Binding
            {
                Type = b.Type is null ? null : Sub(b.Type, map),
                Name = b.Name,
                Target = b.Target is null ? null : Rewrite(b.Target, map),
                Nested = b.Nested is null ? null : CopyBindings(b.Nested, map),
                Line = b.Line, Col = b.Col,
            });
        }
        return made;
    }

    private Expr Rewrite(Expr e, Dictionary<string, TypeRef> map)
    {
        Expr made = RewriteExpr(e, map);

        if (made.File.Length == 0)
        {
            made.File = e.File;
        }

        // The natural type the checker spelt, substituted -- and so made,
        // which is what it was spelt for.
        if (e.NaturalType is not null && !ReferenceEquals(made, e))
        {
            made.NaturalType = Sub(e.NaturalType, map);
        }
        if (e is NameExpr { CaptureOf: not null } captured && made is NameExpr copied)
        {
            copied.CaptureOf = captured.CaptureOf;
        }
        // An `is` pattern's root keeps what it tests (Binder.PatternVerdict):
        // a hoisted subject as copied, a plain one as the name it is.
        if (e.Facts?.PatternOf is { } tested && !ReferenceEquals(made, e))
        {
            (made.Facts ??= new ExprFacts()).PatternOf = made is PatternExpr hoisted ? hoisted.Subject : tested;
        }
        return made;
    }

    /// <summary>The method being copied's parameters and locals declared with a bare type parameter (ThroughTypeParameter).</summary>
    private HashSet<string>? _typeParameterValues;

    /// <summary>Whether a written type is one of this copy's type parameters, bare (`T`, `T?`).</summary>
    private static bool Bare(TypeRef t, Dictionary<string, TypeRef> map)
        => t.Args.Count == 0 && t.ArrayRank == 0 && t.PointerDepth == 0 && map.ContainsKey(t.Name);

    private Expr RewriteExpr(Expr e, Dictionary<string, TypeRef> map)
    {
        switch (e)
        {
            case NameExpr n:
            {
                // A bare name that is a type parameter becomes the type it was
                // bound to; one with type arguments names a specialisation.
                if (n.TypeArgs.Count == 0 && map.TryGetValue(n.Name, out TypeRef? bound))
                {
                    return new NameExpr { Name = bound.Name, Line = n.Line, Col = n.Col };
                }

                if (n.TypeArgs.Count == 0)
                {
                    // A FRESH node, even though nothing changed. Everything
                    // downstream keys its tables by node identity, so two
                    // specialisations sharing one node means the second
                    // binding silently overwrites the first — which presents
                    // as one specialisation using another's field types.
                    return new NameExpr { Name = n.Name, Global = n.Global, Line = n.Line, Col = n.Col };
                }

                List<TypeRef> args = SubAll(n.TypeArgs, map);

                // OPEN WHILE THE METHOD'S OWN TYPE PARAMETERS ARE IN IT, as Sub
                // keeps a type open: `Comparer<T>.Default` inside a generic
                // method is instantiated in each copy of the method, where T is
                // bound. Instantiated here, it made a Comparer$T whose T nothing
                // declares.
                if (AnyMentionsMethodParameter(args))
                {
                    NameExpr open = new() { Name = n.Name, Global = n.Global, Line = n.Line, Col = n.Col };
                    open.WritableTypeArgs.AddRange(args);
                    return open;
                }
                // AND KEPT WITH ITS ARGUMENTS WHERE NO TEMPLATE IS HERE TO
                // MAKE IT: a generic method's copy for one call is made without
                // the templates, and the checker resolves the name there
                // (Binder.CheckName) as it would a written type.
                string made = Instantiate(n.Name, args, n);
                if (made == n.Name)
                {
                    NameExpr kept = new() { Name = n.Name, Global = n.Global, Line = n.Line, Col = n.Col };
                    kept.WritableTypeArgs.AddRange(args);
                    return kept;
                }
                return new NameExpr { Name = made, Global = n.Global, Line = n.Line, Col = n.Col };
            }

            // A GENERIC TYPE NAMED THROUGH ITS NAMESPACE, with its arguments,
            // and not called: `Shapes.Box<int>` of `Shapes.Box<int>.Count`,
            // `System.Collections.Generic.EqualityComparer<int>` of `….Default`.
            // A name with arguments, as a bare `Comparer<int>` is (NameExpr
            // above), by its whole path. Read as a member access, the qualifier
            // was a namespace with nothing in it.
            case MemberExpr { TypeArgs.Count: > 0 } typeNamed when !ReferenceEquals(typeNamed, _callTarget)
                && DottedPath(typeNamed.Target) is string qualifier
                && GenericPath(qualifier + "." + typeNamed.Name, typeNamed.TypeArgs.Count, typeNamed) is not null:
            {
                NameExpr named = new() { Name = qualifier + "." + typeNamed.Name, Line = typeNamed.Line, Col = typeNamed.Col };
                named.WritableTypeArgs.AddRange(typeNamed.TypeArgs);
                Expr instance = Rewrite(named, map);
                // The library's, spelt out: seen without its using, as the
                // program named its namespace (Binder.LibraryGlobal).
                if ((qualifier == "System" || qualifier.StartsWith("System.", StringComparison.Ordinal))
                    && instance is NameExpr { TypeArgs.Count: 0 } madeName && madeName.Name.IndexOf('.') < 0)
                    madeName.Name = Binder.LibrarySpelling + "." + madeName.Name;
                return instance;
            }

            // A GENERIC CHAIN WITH ARGUMENTS BEFORE ITS LAST NAME, not called:
            // `Box<int>.G.List<string>` of `….Made()`, `Box<long>.Inner<int>` of
            // `….Shared` -- a type nested in a generic one, named from outside
            // with the outer's arguments, as a type position joins them
            // (Parser.ParseTypeRef: Box.G.List<int, string>). Its names and
            // every argument along them, when they name a template; read link
            // by link, `Box<int>` had no member G.
            case MemberExpr chained when !ReferenceEquals(chained, _callTarget)
                && Chains.Links(chained) is { Count: > 1 } links && links[0] is NameExpr { Global: false }
                && links.Take(links.Count - 1).Any(link => Chains.Args(link).Count > 0)
                && NestedGenericPath(links, chained) is not null:
            {
                NameExpr named = new() { Name = string.Join(".", links.Select(Chains.Name)), Line = chained.Line, Col = chained.Col };
                foreach (Expr link in links) named.WritableTypeArgs.AddRange(Chains.Args(link));
                return Rewrite(named, map);
            }

            case MemberExpr m:
            {
                MemberExpr made = new()
                {
                    Target = Rewrite(m.Target, map), Name = m.Name,
                    NullConditional = m.NullConditional, Else = m.Else,

                    // AND THE GUARD, which says the null test protecting this
                    // read has already been made -- by the property pattern
                    // that wrote both halves. A copy without it is a read the
                    // checker demands a proof for, and the proof is the line
                    // beside it: `Symbol is { Kind: … }` on a FIELD stopped
                    // compiling, while the same pattern on a local carried on
                    // working because a local is narrowed by the test instead.
                    Guarded = m.Guarded,

                    // A default's name spelt from its declaring type stays
                    // the compiler's own in every copy (Binder.Full).
                    DefaultIn = m.DefaultIn,

                    // `T.Zero`, whose T this copy names its type: a static
                    // abstract member of T's constraint, found on the type
                    // as only a type parameter finds it.
                    ThroughTypeParameter = m.ThroughTypeParameter
                        || m.Target is NameExpr { TypeArgs.Count: 0 } typeParameter && map.ContainsKey(typeParameter.Name)
                        || m.Target is NameExpr { TypeArgs.Count: 0 } typed && _typeParameterValues?.Contains(typed.Name) == true,
                    Line = m.Line, Col = m.Col,
                };
                if (m.TypeArgs.Count > 0) SubInto(made.WritableTypeArgs, m.TypeArgs, map);
                CanonStaticField(made, m, called: ReferenceEquals(m, _callTarget));
                return made;
            }

            case CallExpr c:
            {
                Expr target;
                if (c.Target is NameExpr { TypeArgs.Count: > 0 } method)
                {
                    // In call position these are method type arguments. Type
                    // instantiation drops unknown names, which used to erase
                    // the only inference input of parameterless M<T>() calls.
                    NameExpr named = new() { Name = method.Name, Line = method.Line, Col = method.Col };
                    SubInto(named.WritableTypeArgs, method.TypeArgs, map);
                    target = named;
                }
                else
                {
                    Node? outerCall = _callTarget;
                    _callTarget = c.Target;
                    target = Rewrite(c.Target, map);
                    _callTarget = outerCall;
                }
                CallExpr made = new() { Target = target, FormatHole = c.FormatHole, Line = c.Line, Col = c.Col };
                CanonContextCall(made, c);
                CanonStaticCall(made, c);

                foreach (Expr a in c.Args)
                {
                    made.Args.Add(Rewrite(a, map));
                }

                // The names go with them. Losing them turns
                // `With(nullable: true)` in a template into a positional call
                // in every specialisation -- which is right by accident when
                // the named argument is the first one, and silently wrong the
                // moment it is not.
                if (c.ArgNames.Count > 0) made.WritableArgNames.AddRange(c.ArgNames);
                if (c.LocalArgumentOrder.Count > 0) made.WritableLocalArgumentOrder.AddRange(c.LocalArgumentOrder);
                made.Spans = c.Spans;
                made.Source = c.Source;
                made.HiddenTypeArgs = c.HiddenTypeArgs;
                made.HiddenMade = c.HiddenMade;
                made.HiddenMadeAt = c.HiddenMadeAt;
                made.HiddenNeeds = c.HiddenNeeds;
                made.HiddenNeedBase = c.HiddenNeedBase;
                made.CanonSelf = c.CanonSelf is null ? made.CanonSelf : new ThisExpr { Context = true, Line = c.Line, Col = c.Col };
                made.HiddenNeedMap = c.HiddenNeedMap;
                made.HiddenNeedClassMap = c.HiddenNeedClassMap;
                made.NeedCallee = c.NeedCallee;
                made.NeedClass = c.NeedClass;
                made.NeedCopy = c.NeedCopy;
                made.ResultTupleNames = c.ResultTupleNames is null ? null : new List<string>(c.ResultTupleNames);
                made.ResultTypeUse = c.ResultTypeUse is null ? null : Sub(c.ResultTypeUse, map);
                if (c.ArgumentTypeUses is not null)
                {
                    made.ArgumentTypeUses = new();
                    foreach (var entry in c.ArgumentTypeUses)
                        made.ArgumentTypeUses[entry.Key] = Sub(entry.Value, map);
                }

                // And whether the receiver has already been moved into the
                // arguments. The checker runs more than once now, and a copy
                // that forgot would have the receiver put in twice.
                made.ReceiverAdded = c.ReceiverAdded;
                made.ParamsPacked = c.ParamsPacked;
                made.CapturesPassed = c.CapturesPassed;
                return made;
            }

            case IndexExpr ix:
            {
                IndexExpr made = new() { Target = Rewrite(ix.Target, map), NullConditional = ix.NullConditional, Line = ix.Line, Col = ix.Col };

                foreach (Expr a in ix.Args)
                {
                    made.Args.Add(Rewrite(a, map));
                }
                return made;
            }

            case SizeOfExpr size:
                return new SizeOfExpr { Type = Sub(size.Type, map), Line = size.Line, Col = size.Col };

            case TypeOfExpr typeOf:
                return Canon(new TypeOfExpr
                {
                    Type = Sub(typeOf.Type, map), Line = typeOf.Line, Col = typeOf.Col,
                    // IN A SHARED METHOD COPY, its dictionary's entry (Need).
                    NeedSlot = typeOf.NeedSlot >= 0 ? typeOf.NeedSlot : typeOf.Type.Args.Count > 0 ? Need(typeOf.Type, array: false) : -1,
                }, typeOf, typeOf.Type, arrayToo: true);

            case RefArgExpr reference:
                return new RefArgExpr
                {
                    Target = Rewrite(reference.Target, map), IsOut = reference.IsOut,
                    Declare = reference.Declare is null ? null : Sub(reference.Declare, map),
                    Name = reference.Name, Line = reference.Line, Col = reference.Col,
                };

            case FromEndExpr fromEnd:
                return new FromEndExpr
                {
                    Offset = Rewrite(fromEnd.Offset, map), Line = fromEnd.Line, Col = fromEnd.Col,
                };

            case WithExpr with:
            {
                WithExpr made = new()
                {
                    Source = Rewrite(with.Source, map), Line = with.Line, Col = with.Col,
                };
                CopyInitBody(with.Body, made.Body, map);
                return made;
            }

            case SwitchExpr choice:
            {
                SwitchExpr made = new()
                {
                    Subject = Rewrite(choice.Subject, map), Line = choice.Line, Col = choice.Col,
                };
                foreach (SwitchArm arm in choice.Arms)
                {
                    Expr? copiedWhen = arm.When is null ? null : Rewrite(arm.When, map);
                    SwitchArm copied = new()
                    {
                        Value = arm.Value is null ? null : Rewrite(arm.Value, map),
                        Type = arm.Type is null ? null : Sub(arm.Type, map),
                        Binding = arm.Binding,
                        When = copiedWhen,
                        // The pattern's test is the guard's left half: the
                        // same node in the copy, as in what it copies.
                        Guarded = arm.Guarded,
                        PatternWhen = arm.PatternWhen is not null && arm.When is BinaryExpr { Op: BinOp.AndAlso } joined
                                      && ReferenceEquals(joined.Left, arm.PatternWhen) && copiedWhen is BinaryExpr { Left: var left } ? left : null,
                        Discard = arm.Discard, Result = Rewrite(arm.Result, map),
                        Fallback = arm.Fallback, Line = arm.Line, Col = arm.Col,
                    };
                    // `ICollection<T> c => ...` IN A SHARED COPY, as `is`
                    // (CanonTested): the arm made the test `is` already is --
                    // `_ when <subject> is ICollection<T> c => ...`, which a
                    // switch statement's case label is too, and its name in
                    // scope for the result as a guard's pattern names are.
                    // (Marked as an arm of its own, the type was asked of the
                    // shared copy's own name and no list answered it.)
                    // A shared METHOD copy's arm over its own type parameter
                    // (Shaped) is made the same guard, for the same test.
                    if (arm.Type is { Args.Count: > 0 } written && !arm.Discard && arm.Value is null)
                    {
                        IsExpr test = CanonTested(new IsExpr
                        {
                            Operand = new SubjectExpr { Line = arm.Line, Col = arm.Col },
                            Type = copied.Type!, Binding = arm.Binding, Line = arm.Line, Col = arm.Col,
                        }, new IsExpr { Operand = new SubjectExpr(), Type = written }, written);
                        Shaped(test, new IsExpr { Operand = new SubjectExpr(), Type = written }, written, map);
                        if (test.CanonSlot >= 0 || test.ShapeArgs is not null)
                        {
                            made.Arms.Add(new SwitchArm
                            {
                                Discard = true,
                                When = copied.When is null ? test
                                     : new BinaryExpr { Op = BinOp.AndAlso, Left = test, Right = copied.When, Line = arm.Line, Col = arm.Col },
                                Result = copied.Result, Fallback = copied.Fallback, Line = arm.Line, Col = arm.Col,
                            });
                            continue;
                        }
                    }
                    // `T t => ...` OVER ONE OF THE SHARED COPY'S OWN PARAMETERS,
                    // the same guard over `is T` (Canon): T the word, the arm
                    // tested nothing and matched anything, null and a boxed
                    // int among them for a T of string.
                    else if (arm.Type is { Args.Count: 0, ArrayRank: 0, PointerDepth: 0 } bare && !arm.Discard && arm.Value is null
                             && _canonParams is not null && _canonParams.ContainsKey(bare.Name))
                    {
                        IsExpr test = Canon(new IsExpr
                        {
                            Operand = new SubjectExpr { Line = arm.Line, Col = arm.Col },
                            Type = copied.Type!, Binding = arm.Binding, Line = arm.Line, Col = arm.Col,
                        }, new IsExpr { Operand = new SubjectExpr(), Type = bare }, bare, arrayToo: false);
                        if (test.CanonSlot >= 0)
                        {
                            made.Arms.Add(new SwitchArm
                            {
                                Discard = true,
                                When = copied.When is null ? test
                                     : new BinaryExpr { Op = BinOp.AndAlso, Left = test, Right = copied.When, Line = arm.Line, Col = arm.Col },
                                Result = copied.Result, Fallback = copied.Fallback, Line = arm.Line, Col = arm.Col,
                            });
                            continue;
                        }
                    }
                    made.Arms.Add(copied);
                }
                return made;
            }

            case LambdaExpr lambda:
            {
                LambdaExpr made = new()
                {
                    Body = lambda.Body is null ? null : Rewrite(lambda.Body, map),
                    BlockBody = lambda.BlockBody is null ? null : (Block)Rewrite(lambda.BlockBody, map),
                    Async = lambda.Async, Line = lambda.Line, Col = lambda.Col,
                    Returns = lambda.Returns is null ? null : Sub(lambda.Returns, map), ReturnMods = lambda.ReturnMods,
                    TypesWritten = lambda.TypesWritten, NoSignature = lambda.NoSignature,
                    CanonOrdinal = lambda.CanonOrdinal >= 0 ? lambda.CanonOrdinal : _canonSelf && _canonMade is not null ? _canonLambdas++ : -1,
                    CanonFace = lambda.CanonFace, CanonEntry = lambda.CanonEntry,
                    CanonSelf = lambda.CanonSelf is null ? null : new ThisExpr { Context = true, Line = lambda.Line, Col = lambda.Col },
                };
                if (lambda.Attributes.Count > 0) made.WritableAttributes.AddRange(lambda.Attributes);
                foreach (Param p in lambda.Params)
                {
                    made.WritableParams.Add(new Param
                    {
                        Name = p.Name, Type = Sub(p.Type, map), IsRef = p.IsRef,
                        IsOut = p.IsOut, IsReadOnlyRef = p.IsReadOnlyRef, IsScoped = p.IsScoped,
                        IsParams = p.IsParams, IsThis = p.IsThis,
                        NotNullWhen = p.NotNullWhen, MaybeNull = p.MaybeNull, NotNull = p.NotNull, Caller = p.Caller, CallerArgument = p.CallerArgument, MarshalAs = p.MarshalAs,
                        Default = p.Default is null ? null : Rewrite(p.Default, map),
                        Line = p.Line, Col = p.Col, NameLine = p.NameLine, NameCol = p.NameCol,
                    });
                }
                return made;
            }

            // `default(T)` carries a type and therefore has to be substituted:
            // inside List<T> it is default(T), and in List<long> it must become
            // default(long) or the checker is asked about a type parameter that
            // no longer exists.
            case DefaultExpr df:
                return new DefaultExpr
                {
                    Type = Sub(df.Type, map),
                    OfTypeParameter = df.OfTypeParameter
                        || (df.Type.Args.Count == 0 && df.Type.ArrayRank == 0
                            && df.Type.PointerDepth == 0 && map.ContainsKey(df.Type.Name)),
                    Forgiven = df.Forgiven,
                    Line = df.Line, Col = df.Col,
                };

            case NewExpr nw:
            {
                ParameterMade(nw, map);
                NewExpr made = new()
                {
                    Type = Sub(nw.Type, map),
                    ArraySize = nw.ArraySize is null ? null : Rewrite(nw.ArraySize, map),
                    // A collection expression stays one: the copy is made into
                    // its target's type by the checker, as the original is.
                    Collection = nw.Collection,
                    // Constant bytes stay data (a u8 literal, a constant
                    // byte array read as a span): a copy that forgot would
                    // build the array at every evaluation.
                    Utf8Bytes = nw.Utf8Bytes,
                    Line = nw.Line, Col = nw.Col,
                };

                foreach (Expr a in nw.Args)
                {
                    made.Args.Add(Rewrite(a, map));
                }
                if (nw.ArgNames.Count > 0) made.WritableArgNames.AddRange(nw.ArgNames);
                made.Spans = nw.Spans;
                made.Source = nw.Source;
                if (nw.ArgumentOrder.Count > 0) made.WritableArgumentOrder.AddRange(nw.ArgumentOrder);

                // AND THE ARRAY'S ELEMENTS. `new[] { a, b }` is the whole of
                // the expression, not decoration on it, and a copy that lost
                // them became `new int` -- a type where an array was written.
                if (nw.Elements is { } listed)
                {
                    made.Elements = new List<Expr>();

                    foreach (Expr one in listed)
                    {
                        made.Elements.Add(Rewrite(one, map));
                    }
                }

                // AND THE OBJECT INITIALISER, which is part of the expression
                // and is therefore part of the copy.
                //
                // Forgetting it is silent in the worst way: the clone is a
                // perfectly good `new T(...)` with no members set, so nothing
                // fails to compile and the object simply comes out holding
                // whatever its constructor left. It only shows up once a
                // generic is instantiated -- which on this machine means the
                // moment the standard library is linked, since List and
                // Dictionary are generic -- so the same source worked alone and
                // stopped working in a real program.
                //
                // AND ITS ELEMENTS, for the same reason and with the same
                // failure: a `new List<int> { 1, 2 }` whose copy lost them is
                // an empty list that compiled.
                CopyInitBody(nw.Body, made.Body, map);
                // IN A SHARED METHOD COPY, its dictionary's entry (Need).
                if (nw.Utf8Bytes is null && !nw.Collection && (nw.ArraySize is not null || nw.Args.Count >= 0))
                {
                    // An array given its elements (`new U[] { u }`) as one given
                    // its length.
                    made.NeedSlot = nw.NeedSlot >= 0 ? nw.NeedSlot
                        : nw.ArraySize is not null || nw.Elements is not null && nw.Type is { Name.Length: > 0 } ? Need(nw.Type, array: true)
                        : nw.Elements is null && nw.Type.Args.Count > 0 ? Need(nw.Type, array: false) : -1;
                }
                // An array of a type parameter: its element, as written.
                return nw.ArraySize is not null || nw.Elements is not null ? Canon(made, nw, nw.Type, arrayToo: false, array: true)
                     : nw.Utf8Bytes is null && !nw.Collection ? CanonMadeObject(made, nw, map) : made;
            }

            // The expressions added with tuples, ranges, throw expressions and
            // once-evaluated patterns. A clone that drops any of them is the
            // same silent failure every other omission here has been.
            case SuppressExpr sure:
                return new SuppressExpr
                {
                    Operand = Rewrite(sure.Operand, map), OpensCell = sure.OpensCell, Line = sure.Line, Col = sure.Col,
                };

            case ThrowExpr th:
                return new ThrowExpr { Value = Rewrite(th.Value, map), Line = th.Line, Col = th.Col };

            case RangeExpr rg:
                return new RangeExpr
                {
                    From = rg.From is null ? null : Rewrite(rg.From, map),
                    To = rg.To is null ? null : Rewrite(rg.To, map),
                    Line = rg.Line, Col = rg.Col,
                };

            case PatternExpr pat:
                return new PatternExpr
                {
                    Subject = Rewrite(pat.Subject, map), Test = Rewrite(pat.Test, map),
                    Line = pat.Line, Col = pat.Col,
                };

            case SequenceExpr seq:
                return new SequenceExpr
                {
                    Effect = Rewrite(seq.Effect, map), Value = Rewrite(seq.Value, map),
                    Assignment = seq.Assignment, ReadBackPure = seq.ReadBackPure,
                    Line = seq.Line, Col = seq.Col,
                };

            case SubjectExpr subject:
                return new SubjectExpr { Outer = subject.Outer, Line = subject.Line, Col = subject.Col };

            case TupleExpr tup:
            {
                TupleExpr copy = new() { Line = tup.Line, Col = tup.Col };

                foreach (Expr one in tup.Items)
                {
                    copy.Items.Add(Rewrite(one, map));
                }

                copy.Names.AddRange(tup.Names);
                return copy;
            }

            case UnaryExpr u:
                return new UnaryExpr { Op = u.Op, Operand = Rewrite(u.Operand, map), Line = u.Line, Col = u.Col };

            case BinaryExpr b:
                return new BinaryExpr
                {
                    Op = b.Op, Left = Rewrite(b.Left, map), Right = Rewrite(b.Right, map),
                    PatternNullTest = b.PatternNullTest, PatternConstant = b.PatternConstant,
                    Interpolation = b.Interpolation,
                    Line = b.Line, Col = b.Col,
                };

            case AssignExpr a2:
                return new AssignExpr
                {
                    Op = a2.Op, Target = Rewrite(a2.Target, map), Value = Rewrite(a2.Value, map),
                    Coalescing = a2.Coalescing,
                    Line = a2.Line, Col = a2.Col,
                };

            case ConditionalExpr c2:
                return new ConditionalExpr
                {
                    Cond = Rewrite(c2.Cond, map), Then = Rewrite(c2.Then, map), Else = Rewrite(c2.Else, map),
                    Effect = c2.Effect, RefArms = c2.RefArms,
                    Line = c2.Line, Col = c2.Col,
                };

            case CastExpr cast:
            {
                CastExpr made = new() { Type = Sub(cast.Type, map), Operand = Rewrite(cast.Operand, map), Line = cast.Line, Col = cast.Col };
                // IN A SHARED METHOD COPY, its dictionary's entry (Need): a box
                // of a struct over the hidden arguments is unboxed against it.
                made.NeedSlot = cast.NeedSlot;
                // A cast to a constructed type over the parameters, AND TO T
                // ITSELF, as `x is T` asks it: left the word it is, `(T)o`
                // over an object holding a boxed int, T a string, handed the
                // int back as a string of its bytes (Lowering's CastExpr).
                Shaped(made, cast, cast.Type, map);
                return Canon(made, cast, cast.Type, arrayToo: false);
            }

            case IsExpr isx:
            {
                IsExpr made = new() { Operand = Rewrite(isx.Operand, map), Type = Sub(isx.Type, map), Binding = isx.Binding, Line = isx.Line, Col = isx.Col };
                made.NeedSlot = isx.NeedSlot;
                made.Written = isx.Written;
                Shaped(made, isx, isx.Type, map);
                return Canon(made, isx, isx.Type, arrayToo: false);
            }

            case AsExpr asx:
            {
                AsExpr made = new() { Operand = Rewrite(asx.Operand, map), Type = Sub(asx.Type, map), Line = asx.Line, Col = asx.Col };
                Shaped(made, asx, asx.Type, map);
                return Canon(made, asx, asx.Type, arrayToo: false);
            }

            case AwaitExpr aw:
                return new AwaitExpr { Operand = Rewrite(aw.Operand, map), Line = aw.Line, Col = aw.Col };

            case LiteralExpr l:
                return new LiteralExpr
                {
                    Kind = l.Kind, Text = l.Text, IntValue = l.IntValue, RealValue = l.RealValue,
                    InterpolatedFormat = l.InterpolatedFormat, Line = l.Line, Col = l.Col,
                };

            case ThisExpr written:
                return new ThisExpr { Context = written.Context, Line = e.Line, Col = e.Col };

            case BaseExpr:
                return new BaseExpr { Line = e.Line, Col = e.Col };

            default:
                // Anything not cloned above would be SHARED between
                // specialisations, which is the bug described on NameExpr.
                return e;
        }
    }
}
