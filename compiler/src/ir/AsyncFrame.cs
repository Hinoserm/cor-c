#nullable enable
using System.Text;

namespace Corsac.Lang.Ir;

/// <summary>
/// Where an async method's state lives: the state machine object is the
/// function's first parameter, its resumption index is a 4-byte field, and
/// everything that must survive a suspension -- registers live across it and
/// frame memory -- is laid out from FieldsStart. The object's final size is
/// written into the data item named SizeSymbol, which the kickoff reads.
/// </summary>
public sealed class AsyncFrame
{
    /// <summary>Which body this is: an async method's, or an iterator's MoveNext.</summary>
    public required CoroutineKind Kind { get; init; }

    public required VReg StateMachine { get; init; }
    public required int StateOffset { get; init; }
    public required int FieldsStart { get; init; }
    public required string SizeSymbol { get; init; }

    /// <summary>
    /// What the body returns when it suspends: nothing for an async method's
    /// Invoke, and true for an iterator's MoveNext, which suspends at each
    /// `yield return` having produced an element.
    /// </summary>
    public Operand? SuspendResult { get; init; }

    /// <summary>
    /// The machine may move between suspensions: an `async ValueTask` method's
    /// starts in its kickoff's frame and is copied to the heap at its first
    /// suspension. Every register kept across a suspension that points into
    /// the machine is then kept as an offset from it (AsyncTransform).
    /// </summary>
    public bool MayMove { get; init; }

    /// <summary>
    /// The unwinds that leave the method: an iterator's failure, its outermost
    /// catch-all handing the exception on (Lowering.Iterator). Every other
    /// unwind of a coroutine body may be caught in the body and go on; these
    /// finish it, as its returns do (AsyncTransform's completions).
    /// </summary>
    public List<Instr> LeavingUnwinds { get; } = new();

    /// <summary>
    /// With MayMove, the data word the kickoff reads to decide whether the
    /// machine may start in its frame: cleared by the transform when a
    /// register kept across a suspension may point into the machine or
    /// elsewhere, which no offset can say.
    /// </summary>
    public string? StackSymbol { get; init; }

    /// <summary>
    /// Set once AsyncTransform has made the body a state machine: no marker is
    /// left in it and it may be written to an object's IR archive. What stays
    /// is the record that it was async, which later passes read (a frame
    /// slot does not survive a suspension).
    /// </summary>
    public bool Lowered { get; set; }

    /// <summary>The markers lowering puts around the continuation registration.</summary>
    public const string Suspend = "__suspend";
    public const string Resume = "__resume";
}

/// <summary>
/// The two bodies made resumable at their suspensions. They differ in what
/// their own catch-all ends: an ASYNC body's takes every exception its body
/// and its awaits throw and keeps it in the Task, as often as they throw; an
/// ITERATOR's MoveNext ends only the stop signal Dispose resumes it with
/// (Runtime.IteratorStop) and hands everything else on to its caller.
/// </summary>
public enum CoroutineKind : byte
{
    Async,
    Iterator,
}
