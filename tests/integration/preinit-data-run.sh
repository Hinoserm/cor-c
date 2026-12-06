#!/bin/sh
# DATA NEVER ENDS THE LINK'S RUN OF STATICS (Binder.StaticInitialisersOf,
# Binder.InitialiserClasses). Of a type's statics, the link may lay down made
# (Lto.Preinit) those up to the first initialiser that runs code: that one may
# read a later field, null then in .NET. A default or a constant between two
# candidates reads nothing -- laid down as data, or stored after code -- so
# the candidate after it is still one; code there ends the run. Told apart by
# the link's count of candidates (--preinit-report: "X of Y statics", Y the
# candidates the binder marked), the same program four ways: nothing between,
# a default between (DataInitialiser, stored after the candidate A), a
# constant between (PreinitConstant), code between (one candidate fewer: B).
set -eu
root=$(CDPATH= cd -- "$(dirname -- "$0")/../.." && pwd)
cd "$root"
corc=${CORC:-$root/compiler/bin/managed/Release/net10.0/corc}
mkdir -p "$root/build"
work=$(mktemp -d "$root/build/preinit-data-run.XXXXXX")

fail() { printf 'FAIL %s\n' "$1"; exit 1; }

# $1: the program's name, $2: what stands between the two candidates.
program() {
    cat > "$work/$1.cor" <<EOF
using System;

class Box { public int V; public Box(int v) { V = v; } }

static class Held
{
    public static readonly Box A = new Box(1);
    $2
    public static readonly Box B = new Box(2);
}

static class Program
{
    public static int Compute() => 3;
    static int Main()
    {
        Console.WriteLine(Held.A.V + Held.B.V);
        return 0;
    }
}
EOF
    "$corc" --lib-root "$root" compile --preinit-report "$work/$1.cor" -o "$work/$1" 2> "$work/$1.log" \
        || { cat "$work/$1.log"; fail "$1 did not compile"; }
    test "$("$work/$1")" = 3 || fail "$1 did not print 3"
    # "preinit: X of Y statics laid down made, ..." -> "X Y"
    sed -n 's/^preinit: \([0-9]*\) of \([0-9]*\) statics laid down made.*/\1 \2/p' "$work/$1.log" | head -n 1 > "$work/$1.count"
    test -s "$work/$1.count" || { cat "$work/$1.log"; fail "$1: no count of statics in the link's report"; }
}

program none ''
program default 'public static int N = default;'
program constant 'public static int N = 5;'
program code 'public static int N = Program.Compute();'

# The candidates the binder marked (Y), and those the link made (X).
marked() { cut -d' ' -f2 "$work/$1.count"; }
made() { cut -d' ' -f1 "$work/$1.count"; }
for kind in default constant; do
    test "$(marked $kind)" = "$(marked none)" || fail "a $kind between two candidates changed the candidates: $(marked none), then $(marked $kind)"
    test "$(made $kind)" = "$(made none)" || fail "a $kind between two candidates changed what the link made: $(made none), then $(made $kind)"
done
test "$(marked code)" = "$(($(marked none) - 1))" || fail "code between two candidates: $(marked code) candidates, not one fewer than $(marked none) (B should no longer be one)"

printf 'PASS data never ends the run of statics (%s, default %s, constant %s, code %s): %s\n' \
    "$(cat "$work/none.count")" "$(cat "$work/default.count")" "$(cat "$work/constant.count")" "$(cat "$work/code.count")" "$work"
