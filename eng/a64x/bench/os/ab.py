#!/usr/bin/env python3
# Runs a guest command on two builds of the CLI (or more) in turns and compares what it prints: lines
# "NAME N T ms V ns/op" (osb), "NAME N T ms V us/op" (the shell loops) or "@@ NAME rc=R ms=T [DIGEST]" (the scripts
# of eng/a64x/bench: node-bench.sh, sdk-bench.sh). Per metric: the median and the least of each build, and the
# ratio of the last build's median to the first's; a step that failed, or printed something else on one build
# than on another, is said. The hosts at hand differ by a tenth from run to run and by more from minute to minute:
# only runs taken in turns compare.
#   ab.py ROUNDS 'GUEST COMMAND' [-- CLI ARGS...]
# The builds are directories that hold Rulidot.Cli.dll, named by the environment: $BASE and $NEW, or those that
# $BUILDS lists ("BASE NEW1 NEW"); $NAME_ENV is environment for the build NAME alone ("VARIABLE=value ...").
# $BENCH is the directory mounted at /b in the guest (default: out/ beside this). Each build is run from its own
# checkout (the CLI finds the kernel from where it is run); a run of the CLI that ends with another status than 0,
# or measures nothing, is said too.
import os, re, subprocess, sys, statistics
rounds = int(sys.argv[1]); command = sys.argv[2]
extra = sys.argv[4:] if len(sys.argv) > 3 and sys.argv[3] == '--' else []
bench = os.environ.get('BENCH', os.path.join(os.path.dirname(os.path.abspath(__file__)), 'out'))
builds = [(name, os.environ[name]) for name in os.environ.get('BUILDS', 'BASE NEW').split()]
# (a build's own environment: $NAME_ENV, "VARIABLE=value ..." for the build NAME)
envs = {name: dict(os.environ, **dict(pair.split('=', 1) for pair in os.environ.get(name + '_ENV', '').split())) for name, _ in builds}
failed = []; digests = {}
def checkout(directory):
    # (a build runs in its own checkout, where there is one above it: the CLI finds the kernel, and its saved
    # assemblies, from where it is run)
    d = os.path.abspath(directory)
    while d != os.path.dirname(d):
        if os.path.exists(os.path.join(d, 'kernel', 'unkernel.cil.dll')): return d
        d = os.path.dirname(d)
    return None
# A build that is in no checkout would take the kernel of the directory this is run in, which may be another
# build's: such a build needs its kernel named (-- --kernel FILE), or this compares nothing
checkouts = {name: checkout(dll) for name, dll in builds}
if '--kernel' not in extra:
    lost = [f'{name} ({dll})' for name, dll in builds if checkouts[name] is None]
    if lost: sys.exit(f'ab.py: no checkout with kernel/unkernel.cil.dll above {", ".join(lost)}: name the kernel (-- --kernel FILE)')
def run(name, dll, round):
    args = ['dotnet', dll + '/Rulidot.Cli.dll', '--no-net', '--mount', bench + ':/b:ro'] + extra + ['--exec', command]
    if not any(a == '--distro' for a in extra): args[2:2] = ['--distro', 'none']
    try:
        ran = subprocess.run(args, capture_output=True, text=True, env=envs[name], cwd=checkouts[name], timeout=3600)
    except subprocess.TimeoutExpired:
        failed.append(f'{name}: round {round} did not end within an hour')
        return []
    out = ran.stdout
    # (with --exec the CLI ends with the guest command's status, and with its own where the machine failed)
    if ran.returncode != 0: failed.append(f'{name}: the CLI ended with {ran.returncode} in round {round}')
    found = []; seen = {}
    def add(step, value, unit):
        seen[step] = seen.get(step, 0) + 1
        key = step if seen[step] == 1 else f'{step}#{seen[step]}'
        found.append((key, value, unit))
        return key
    for line in out.replace('\r', '').split('\n'):
        m = re.search(r'([\w()/.-]+)\s+(\d+)\s+([\d.]+) ms\s+([\d.]+) (ns|us)/op', line)
        if m: add(m.group(1), float(m.group(4)), m.group(5)); continue
        m = re.search(r'@@ (\S+) (?:rc=(\d+) )?ms=(\d+)(?: (\w+))?', line)
        if not m: continue
        key = add(m.group(1), float(m.group(3)), 'ms')
        if m.group(2) not in (None, '0'): failed.append(f'{name}: {key} ended with {m.group(2)}')
        if m.group(4): digests.setdefault(key, {}).setdefault(m.group(4), set()).add(name)
    if not found: failed.append(f'{name}: nothing measured in round {round}')
    return found
results = {name: {} for name, _ in builds}; order = []; units = {}
for r in range(rounds):
    # (the order of the builds turns with the rounds)
    turn = builds[r % len(builds):] + builds[:r % len(builds)]
    for name, dll in turn:
        for key, value, unit in run(name, dll, r + 1):
            results[name].setdefault(key, []).append(value); units[key] = unit
            if key not in order: order.append(key)
    print(f'round {r + 1} of {rounds}', file=sys.stderr, flush=True)
names = [n for n, _ in builds]
print(f'{"":16}' + ''.join(f'{n + " median":>14}{"least":>10}' for n in names) + (f'{names[-1] + "/" + names[0]:>12}' if len(names) > 1 else ''))
for key in order:
    row = f'{key:16}'
    meds = []
    for n in names:
        v = results[n].get(key, [])
        if len(v) != rounds and v: failed.append(f'{n}: {key} measured in {len(v)} of {rounds} rounds')
        if not v: row += f'{"-":>14}{"-":>10}'; meds.append(None); continue
        med = statistics.median(v); meds.append(med)
        row += f'{med:>11.0f} {units[key]}{min(v):>10.0f}'
    if len(names) > 1 and meds[0] and meds[-1]: row += f'{meds[-1] / meds[0]:>12.2f}'
    print(row)
for line in failed: print('FAILED  ' + line)
for key, by in digests.items():
    if len(by) > 1: print(f'DIFFERS {key}: ' + '; '.join(f'{d} on {", ".join(sorted(who))}' for d, who in by.items()))
if digests and not any(len(by) > 1 for by in digests.values()) and not failed: print('every step ended with 0 and printed the same on every build and in every round')
