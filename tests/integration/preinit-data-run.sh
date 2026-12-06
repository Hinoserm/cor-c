#!/bin/sh
# DATA NEVER ENDS THE LINK'S RUN OF STATICS (Binder.StaticInitialisersOf,
# Binder.InitialiserClasses). Of a type's statics, the link may lay down made
# (Lto.Preinit) those up to the first initialiser that runs code: that one may
# read a later field, null then in .NET. A default or a constant between two
# candidates reads nothing -- laid down as data, or stored after code -- so
# the candidate after it is still one; code there ends the run. Told apart by
# the link's count of candidates (--preinit-report), the same program three
# ways: nothing between, a default between, code between.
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
program code 'public static int N = Program.Compute();'

none=$(cat "$work/none.count"); default=$(cat "$work/default.count"); code=$(cat "$work/code.count")
test "$default" = "$none" || fail "a default between two candidates changed the link's count: $none, then $default"
test "$code" != "$none" || fail "code between two candidates left the count as it was ($none): B should no longer be a candidate"

printf 'PASS data never ends the run of statics (%s, default %s, code %s): %s\n' "$none" "$default" "$code" "$work"
