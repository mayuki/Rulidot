#!/usr/bin/env python3
# Two machines at once, each on host CPUs of its own, that differ in one thing: by default one with free page
# reporting and one without. On a host whose speed changes from second to second, two runs one after the other
# say little about what differs between them; two at the same time have the host's phases in common, or show that a
# phase is one machine's alone (docs/process-start-performance.md, Free page reporting is not what moves a system
# call's time).
#   pair.py PAIRS ROUNDS ['MODE:ITERATIONS'] [-- CLI ARGS...]
# $A_ARGS and $B_ARGS are the CLI's arguments for each machine (default: none and --no-free-page-reporting), $A_ENV
# and $B_ENV their environment ("RULIDOT_HUGEPAGES=0"). $CLI is the directory that holds Rulidot.Cli.dll (default:
# the Release build of this checkout), $BENCH the directory mounted at /b (default: out/ beside this, which build.sh
# fills), $CPUS the host CPUs of the two ("0,1 2,3": two each, so that the runtime's compiler has one beside the
# machine's); the machines change CPUs from one pair to the next. Needs taskset.
#
# Every machine runs sysr.sh's mode (default stat:120000): ROUNDS rounds in one process, after a run that has the
# kernel's code compiled. For each machine of each pair: its rounds' least, tenth, median and ninetieth ns, and how
# many were slow (more than 1.4 times the least round of the two machines). Then all pairs of each side together.
import glob, os, re, statistics, subprocess, sys, threading

args = sys.argv[1:]
extra = []
if '--' in args:
    extra = args[args.index('--') + 1:]
    args = args[:args.index('--')]
if len(args) < 2: sys.exit("usage: pair.py PAIRS ROUNDS ['MODE:ITERATIONS'] [-- CLI ARGS...]")
pairs, rounds = int(args[0]), int(args[1])
mode, iterations = (args[2] if len(args) > 2 else 'stat:120000').split(':')
here = os.path.dirname(os.path.abspath(__file__))
root = os.path.abspath(os.path.join(here, '..', '..', '..', '..'))
bench = os.environ.get('BENCH', os.path.join(here, 'out'))
cli = os.environ.get('CLI') or next(iter(sorted(glob.glob(os.path.join(root, 'src', 'Rulidot.Cli', 'bin', 'Release', '*')))), '')
if not os.path.exists(os.path.join(cli, 'Rulidot.Cli.dll')): sys.exit(f'pair.py: no Rulidot.Cli.dll in {cli or "a Release build of this checkout"} (dotnet build src/Rulidot.Cli -c Release, or $CLI)')
cpus = os.environ.get('CPUS', '0,1 2,3').split()
sides = [('A', os.environ.get('A_ARGS', '').split(), os.environ.get('A_ENV', '').split()),
         ('B', os.environ.get('B_ARGS', '--no-free-page-reporting').split(), os.environ.get('B_ENV', '').split())]
command = f'cp /b/sysr.a64 /tmp/sysr; /tmp/sysr {mode} {int(iterations) * 3} 2 > /dev/null; /tmp/sysr {mode} {iterations} {rounds}'

def run(side, cpu, into):
    _, its, env = side
    ran = subprocess.run(['taskset', '-c', cpu, 'dotnet', os.path.join(cli, 'Rulidot.Cli.dll'), '--distro', 'none', '--no-net', *its, '--mount', bench + ':/b:ro', *extra, '--exec', command],
                         capture_output=True, text=True, env=dict(os.environ, **dict(pair.split('=', 1) for pair in env)), cwd=root, timeout=3600)
    for line in ran.stdout.replace('\r', '').split('\n'):
        m = re.match(r'^(\w+)((?: [\d.]+/[\d.]+)+)\s*$', line.strip())
        if m: into.extend(float(pair.split('/')[0]) for pair in m.group(2).split())
    if not into: print(f'{side[0]}: no rounds (the CLI ended with {ran.returncode}): {ran.stderr[-300:]}', file=sys.stderr)

def at(values, part): return sorted(values)[min(len(values) - 1, int(part * len(values)))]
def line(name, values, slow):
    if not values: return f'{name}: no rounds'
    return (f'{name}: {len(values):4} rounds, least {min(values):6.0f}, tenth {at(values, .1):6.0f}, median {statistics.median(values):6.0f}, '
            f'ninetieth {at(values, .9):6.0f}, most {max(values):6.0f} ns; slow {100 * sum(v > slow for v in values) / len(values):3.0f}%')

print(f'A: {" ".join(sides[0][1] + sides[0][2]) or "(the defaults)"}    B: {" ".join(sides[1][1] + sides[1][2]) or "(the defaults)"}    {mode}, {iterations} a round')
everything = {'A': [], 'B': []}
for pair in range(pairs):
    got = {'A': [], 'B': []}
    order = cpus if pair % 2 == 0 else cpus[::-1]
    threads = [threading.Thread(target=run, args=(side, order[i], got[side[0]])) for i, side in enumerate(sides)]
    for t in threads: t.start()
    for t in threads: t.join()
    if not got['A'] or not got['B']: continue
    slow = 1.4 * min(min(got["A"]), min(got["B"]))
    for i, (name, _, _) in enumerate(sides):
        print(f'pair {pair + 1} ' + line(f'{name} on CPUs {order[i]:5}', got[name], slow), flush=True)
        everything[name].extend((v, slow) for v in got[name])
for name in 'AB':
    values = everything[name]
    if values:
        print(f'all    {name}: {len(values):4} rounds, least {min(v for v, _ in values):6.0f}, tenth {at([v for v, _ in values], .1):6.0f}, '
              f'median {statistics.median(v for v, _ in values):6.0f} ns; slow {100 * sum(v > s for v, s in values) / len(values):3.0f}%')
