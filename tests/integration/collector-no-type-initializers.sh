#!/bin/sh
# NO TYPE INITIALIZER IN THE COLLECTOR (i386 and x86-64). One static of Gc,
# HeapChunks, GcLock, GcThreads or GcRoots with an initializer -- even
# `= NoCycle`, even `= null!` -- gives its type an initializer, and every read
# of that type's statics a test of whether it has run, with a call under it.
# From the marker that call is a way into an allocation and so into a
# collection: the marker becomes a call cycle, the inliner keeps every call
# into a cycle, and MarkRef stayed a call in each scan loop (Gc.MarkRef). So:
# no collector function calls a StaticInit$, and nothing calls MarkRef.
set -eu
root=$(CDPATH= cd -- "$(dirname -- "$0")/../.." && pwd)
cd "$root"
corc=${CORC:-$root/compiler/bin/managed/Release/net10.0/corc}
mkdir -p "$root/build"
work=$(mktemp -d "$root/build/collector-no-type-initializers.XXXXXX")

fail() { printf 'FAIL %s\n' "$1"; exit 1; }

for target in x86 x86-64; do
    "$corc" --lib-root "$root" compile --target "$target" tests/language/2435_the_stop_in_steps_loses_no_object.cor -o "$work/$target" 2> "$work/$target.log" \
        || { cat "$work/$target.log"; fail "test 2435 did not compile for $target"; }
    objdump -d --no-show-raw-insn "$work/$target" > "$work/$target.s"
    # Each call or tail jump to ANOTHER FUNCTION'S START, as "caller callee":
    # a jump to a label of a function's own (<fn+0x..>) is no call.
    awk '/^[0-9a-f]+ <.*>:$/ { fn = substr($2, 1, length($2) - 1); next }
         /\t(call|jmp)[a-z]* +[0-9a-f]+ </ { if (index($NF, "+") == 0) print fn, $NF }' "$work/$target.s" > "$work/$target.calls"
    # NOT A PASS BY SEEING NOTHING: the collector's functions, and at least
    # one scan loop, are there to be looked at by the names the checks below
    # use. (Which scan loops stand as functions of their own is the
    # inliner's choice: ScanRange is put in place in its callers on x86-64.)
    for name in '<m_Gc_' '<m_HeapChunks_'; do
        grep -q "^$name" "$work/$target.calls" || fail "no calls from $name functions to look at ($target): symbols missing or renamed"
    done
    grep -qE '^<m_Gc_(ScanObject|ScanRange|ScanBlockWithin|ScanRootsAttributed)_' "$work/$target.calls" \
        || fail "no scan loop to look at ($target): symbols missing or renamed"
    if grep -E '^<m_(Gc|HeapChunks|GcLock|GcThreads|GcRoots)_' "$work/$target.calls" | grep -F 'StaticInit$' > "$work/$target.inits"; then
        cat "$work/$target.inits"; fail "a collector function runs a type initializer ($target)"
    fi
    # MarkRef put in place wherever it is called -- the scan loops, and
    # whatever a scan loop was put in place in: no call of it anywhere.
    if awk '$2 ~ /^<m_Gc_MarkRef_/' "$work/$target.calls" | grep . > "$work/$target.markref"; then
        cat "$work/$target.markref"; fail "MarkRef is called, not put in place ($target)"
    fi
    "$work/$target" > "$work/$target.run" 2>&1 || { cat "$work/$target.run"; fail "test 2435 did not run for $target"; }
done

printf 'PASS collector has no type initializer: %s\n' "$work"
