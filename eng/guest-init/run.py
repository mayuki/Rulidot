"""Paired fresh-process NativeAOT starts. Run from the repository root."""
import argparse
import csv
import os
from pathlib import Path
import random
import subprocess
import time

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("binary", type=Path)
parser.add_argument("images", type=Path)
parser.add_argument("results", type=Path)
parser.add_argument("--cpus", type=int, nargs="+", default=[1, 2])
parser.add_argument("--variants", nargs="+", default=["base", "box", "group", "fast", "both"])
parser.add_argument("--rounds", type=int, default=64)
parser.add_argument("--seed", type=int, default=311)
parser.add_argument("--distro", type=Path)
parser.add_argument("--offline", action="store_true")
parser.add_argument("--append")
args = parser.parse_args()
if args.rounds < 2 or args.rounds % 2:
    parser.error("--rounds must be positive and even")
env = {k: v for k, v in os.environ.items() if not k.startswith(("INITBENCH_", "RULIDOT_CPU_"))}
env.update(RULIDOT_HYPERVISOR="off", RULIDOT_TRACE_START="0")
if args.distro:
    env["INITBENCH_DISTRO"] = str(args.distro.resolve(strict=True))
if args.offline:
    env["INITBENCH_OFFLINE"] = "1"
if args.append:
    env["INITBENCH_APPEND"] = args.append


def boot(cpus, variant):
    result = subprocess.run([args.binary.resolve(), args.images / (variant + ".cpio"), str(cpus)],
                            env=env, timeout=60, stdout=subprocess.PIPE, text=True, check=True)
    ms, instructions, blocks, translation = result.stdout.strip().split(",")
    if float(ms) <= 0 or int(instructions) <= 0 or int(blocks) <= 0:
        raise ValueError(result.stdout)
    return ms, instructions, blocks, translation


rng = random.Random(args.seed)
pairs = args.cpus * (args.rounds // 2)
rng.shuffle(pairs)
counts = dict.fromkeys(args.cpus, 0)
start = time.monotonic()
with args.results.open("x", newline="") as f:
    writer = csv.writer(f)
    writer.writerow(["cpus", "round", "variant", "boot_ms", "instructions", "blocks", "translation_ms"])
    for cpu in counts:
        for v in args.variants:
            boot(cpu, v)
    for index, cpu in enumerate(pairs, 1):
        order = rng.sample(args.variants, len(args.variants))
        for variants in (order, reversed(order)):
            counts[cpu] += 1
            for v in variants:
                writer.writerow([cpu, counts[cpu], v, *boot(cpu, v)])
                f.flush()
        if index % 4 == 0 or index == len(pairs):
            print(f"{index}/{len(pairs)} pairs of rounds, {counts}, {time.monotonic()-start:.1f}s", flush=True)
