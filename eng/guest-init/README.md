# Guest initialization benchmarks

This benchmark boots one Native AOT executable with different versions of the base
initramfs. The regular kernel build uses `both`. All variants use the pinned release,
the same X.Org configuration and the same kwtty patch. The benchmark uses the regular
[guest patches](../../kernel/guest/init/) and bundling code.

| Variant | Guest changes |
|---|---|
| `base` | Original scripts and kwbox with the kwtty patch |
| `box` | Rebuilt kwbox including the new applet, original scripts |
| `group` | `kwbox init early` for the four early mounts and `kwbox init devices` for the common rc setup |
| `fast` | Shell builtin to read the command line, a single disk probe when needed, cleanup only after attempting an overlay |
| `both` | Both sets of script changes |

The grouped setup handles cgroup2, devpts, shared memory, the standard file descriptor
links, the lock directory and the hostname. Device-specific permissions, hotplug,
binfmt_misc and networking stay in the original scripts. The disk probe reads the
ext4 and EROFS labels from the same sector of each wd device. The shell still selects
the root, mounts the data disk and handles overlay failures.

## Running on Linux x64

Use the .NET 10 Native AOT toolchain, Zig 0.16.0, Git, Python 3.10+ and NumPy for
the summary. Run from the repository root. Set `src` to an unkernel Git checkout
containing the release commit in the manifest. The checkout used by
`eng/build-kernel.sh` works. Use a fresh output directory for each run.

```bash
src=artifacts/kernel-build/unkernel
release=$(python3 -c 'import json; print(json.load(open("upstream/manifest.json"))["release"]["commit"])')
out=$(mktemp -d)
eng/fetch-unkernel.sh "$out/release.wasm"
eng/build-kwbox.sh "$src" "$release" "$out/kwbox"
eng/build-kwbox.sh "$src" "$release" "$out/kwbox.base" --baseline
python3 eng/guest-init/prepare.py "$out/release.wasm" "$out/kwbox" "$out/images" --baseline "$out/kwbox.base"
dotnet publish eng/guest-init/GuestInitBench.csproj -c Release -r linux-x64 -p:RulidotAot=true -p:RulidotKernelFiles=false -p:RulidotKernelCpuBeside=false -o "$out/native"
bench="$out/native/GuestInitBench"
python3 eng/guest-init/check.py "$bench" "$out/images"
python3 eng/guest-init/run.py "$bench" "$out/images" "$out/boot.csv" --rounds 64 --cpus 1 2
python3 eng/guest-init/summarize.py "$out/boot.csv"
```

`check.py` also accepts `--alpine IMAGE` and `--debian IMAGE` for the matching read-only
distro images. It creates temporary sparse data disks. `run.py` accepts `--distro IMAGE`,
`--offline`, `--append kw.root=base` and `--variants base both` for additional comparisons.
The guest script patches apply to the header-stripped files in the pinned initramfs.

Each sample measures machine creation through successful completion of the first
`true` command in a fresh host process. Reading the initramfs, checking `nproc`
and disposing the machine are outside the timer. Each variant warms up once per CPU
count. Each pair of rounds runs the variants in random order and then in reverse.
The summary reports the median paired change in milliseconds, a 95% percentile
bootstrap interval resampling pairs of rounds, and the median paired percentage.
Negative changes mean a shorter startup.
