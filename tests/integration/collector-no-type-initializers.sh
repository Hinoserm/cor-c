#!/bin/sh
# NO TYPE INITIALIZER IN THE COLLECTOR (i386 and x86-64). One static of Gc,
# HeapChunks, GcLock, GcThreads or GcRoots with an initializer -- even
# `= NoCycle`, even `= null!` -- gives its type an initializer, and every read
# of that type's statics a test of whether it has run, with a call under it.
# From the marker that call is a way into an allocation and so into a
# collection: the marker becomes a call cycle, the inliner keeps every call
# into a cycle, and MarkRef stayed a call in each scan loop (Gc.MarkRef). So:
# no collector function calls a StaticInit$, and none of the scan loops calls
# MarkRef.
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
    # Each call, under the function it is in.
    awk '/^[0-9a-f]+ <.*>:$/ { fn = $2 } /call/ { print fn, $NF }' "$work/$target.s" > "$work/$target.calls"
    if grep -E '^<m_(Gc|HeapChunks|GcLock|GcThreads|GcRoots)_' "$work/$target.calls" | grep -F 'StaticInit$' > "$work/$target.inits"; then
        cat "$work/$target.inits"; fail "a collector function runs a type initializer ($target)"
    fi
    if grep -E '^<m_Gc_(ScanObject|ScanRange|ScanBlockWithin|ScanRootsAttributed)_' "$work/$target.calls" | grep -F 'm_Gc_MarkRef_' > "$work/$target.markref"; then
        cat "$work/$target.markref"; fail "a scan loop calls MarkRef ($target)"
    fi
    "$work/$target" > "$work/$target.run" 2>&1 || { cat "$work/$target.run"; fail "test 2435 did not run for $target"; }
done

printf 'PASS collector has no type initializer: %s\n' "$work"
