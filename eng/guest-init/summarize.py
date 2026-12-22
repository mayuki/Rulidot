"""Summarize paired runs. Each random order and its reversal form a bootstrap block."""
import csv
from pathlib import Path
import sys

import numpy as np


def summarize(path):
    with path.open() as f:
        rows = list(csv.DictReader(f))
    rng = np.random.default_rng(907)
    with path.with_suffix(".summary.csv").open("w", newline="") as f:
        writer = csv.writer(f)
        writer.writerow("cpus ref variant n ref_ms ms ref_p90 p90 delta_ms low high pct ref_ins ins ref_blocks blocks".split())
        for cpu in sorted({int(row["cpus"]) for row in rows}):
            data = {}
            for row in rows:
                if int(row["cpus"]) != cpu:
                    continue
                runs = data.setdefault(row["variant"], [])
                if int(row["round"]) != len(runs) + 1:
                    raise ValueError("missing or duplicate round")
                runs.append([float(row["boot_ms"]), int(row["instructions"]), int(row["blocks"])])
            n = len(data["base"])
            if n % 2 or any(len(runs) != n for runs in data.values()):
                raise ValueError("incomplete block")
            indices = rng.integers(0, n // 2, size=(20000, n // 2))
            for ref, base in data.items():
                for variant, sample in data.items():
                    if ref == variant or (ref != "base" and variant != "both"):
                        continue
                    b, bi, bb = np.array(base).T
                    s, si, sb = np.array(sample).T
                    diff = s - b
                    draws = diff.reshape(-1, 2)[indices].reshape(len(indices), n)
                    lo, hi = np.percentile(np.median(draws, axis=1), [2.5, 97.5])
                    delta = np.median(diff)
                    pct = np.median((s / b - 1) * 100)
                    writer.writerow([cpu, ref, variant, n, *np.round([
                        np.median(b), np.median(s), np.percentile(b, 90), np.percentile(s, 90),
                        delta, lo, hi, pct, np.median(bi), np.median(si), np.median(bb), np.median(sb)
                    ], 4)])
                    print(f"{cpu} CPU {ref:5} -> {variant:5}  {n:3} pairs   "
                          f"{np.median(b):.2f} -> {np.median(s):.2f} ms   "
                          f"{delta:+.2f} [{lo:+.2f}, {hi:+.2f}]  {pct:+.1f}%")


for arg in sys.argv[1:]:
    summarize(Path(arg))
