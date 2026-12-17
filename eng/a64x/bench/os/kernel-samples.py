#!/usr/bin/env python3
# Where the samples of a run of the CLI under perf are: by kind (the guest's kernel, the guest's code, the engine,
# the runtime's JIT, ...) and, for the guest's kernel, by what its functions are for and which have the most. The
# kernel's functions have their names in a profile, since the kernel is compiled to CIL: Wasm.F<n>::<name>.
#   DOTNET_PerfMapEnabled=1 DOTNET_EnableWriteXorExecute=0 perf record -o run.data -F 999 -e cpu-clock -- \
#       dotnet src/Rulidot.Cli/bin/Release/net10.0/Rulidot.Cli.dll ...
#   kernel-samples.py run.data [TOP]          ($PERF names another perf than the one on the path)
# docs/guest-cpu-engine.md, The kernel's CRC-32C.
import collections, os, re, subprocess, sys
perf = os.environ.get("PERF", "perf")
data = sys.argv[1]; top = int(sys.argv[2]) if len(sys.argv) > 2 else 25
out = subprocess.run([perf, "script", "-i", data, "-F", "comm,ip,sym,dso"], capture_output=True, text=True).stdout
kinds = collections.Counter(); kernel = collections.Counter(); groups = collections.Counter(); total = 0; kthreads = 0
GROUPS = [
    ("zstd (erofs, squashfs)", r"^(ZSTD_|HUF_|FSE_|BIT_|zstd_|z_erofs_zstd|XXH)"),
    ("decompression, the rest", r"^(z_erofs_|LZ4_|lzma|xz_|zlib_|inflate|erofs_.*decomp)"),
    ("crc32, crc32c, crc16", r"^(crc32|crc16|__crc32|crc_|ext4_.*csum|ext4_chksum|jbd2_.*csum|jbd2_chksum)"),
    ("checksums of the network (csum_*)", r"^(csum_|ip_fast_csum|do_csum|__skb_checksum|skb_checksum|ip_compute_csum|tcp_v4_check|udp.*csum|inet_gro|nf_.*csum)"),
    ("crypto and random (chacha, blake2s, sha, aes)", r"^(chacha|blake2s|sha1|sha256|sha512|aes|crypto_|_get_random|get_random|crng|random_|extract_|mix_|siphash|hsiphash|md5|poly1305|ghash)"),
    ("memory copies in the kernel's functions", r"^(memcpy|memmove|memset|copy_page|clear_page|__memcpy|_copy_to_user|_copy_from_user|copy_to_user|copy_from_user|raw_copy|__copy)"),
]
for line in out.splitlines():
    # (a thread's name may have numbers in it, "kernel task 34": the address is the field of 8 to 16 hex digits)
    m = re.match(r"\s*(.+?)\s+([0-9a-f]{8,16})\s+(.*?)\s+\((.*)\)\s*$", line)
    if not m: continue
    comm, ip, sym, dso = m.groups(); total += 1
    on_kernel_thread = comm.startswith("kernel")
    if on_kernel_thread: kthreads += 1
    w = re.search(r"Wasm\.\w+::([^\s(\[]+)", sym)
    if w:
        name = w.group(1); kinds["the guest's kernel (its functions, compiled)"] += 1
        kernel[name] += 1
        for g, pattern in GROUPS:
            if re.match(pattern, name): groups[g] += 1; break
    elif "Rulidot.GuestCpu" in sym: kinds["the engine (its C# code)"] += 1
    elif "Rulidot." in sym: kinds["the host's C# code"] += 1
    elif dso.startswith("[kernel") or dso == "[unknown]" and int(ip, 16) >> 63: kinds["the host's own kernel"] += 1
    elif "libclrjit" in dso or "Tiered JIT" in comm: kinds["the runtime's JIT"] += 1
    elif "libcoreclr" in dso: kinds["the runtime (libcoreclr)"] += 1
    # (code that perf has no name for, on a thread that runs the kernel: what the engine made of the guest's code)
    elif sym == "[unknown]" and (dso in ("[unknown]", "") or dso.startswith("//anon") or "memfd" in dso or dso.startswith("/tmp/perf-")):
        kinds["the guest's code (the engine's machine code)" if on_kernel_thread else "code without a name, other threads"] += 1
    elif "libc.so" in dso or "libSystem" in dso or "[vdso]" in dso: kinds["libc, the runtime's native libraries"] += 1
    else: kinds["other managed code and the rest"] += 1
print(f"{data}: {total} samples, {100 * kthreads / max(total, 1):.0f}% on the threads that run the kernel")
for k, n in kinds.most_common(): print(f"  {100 * n / total:5.1f}%  {k}")
gk = kinds["the guest's kernel (its functions, compiled)"]
print(f"of the guest's kernel ({100 * gk / max(total, 1):.1f}% of all):")
for g, _ in GROUPS: print(f"  {100 * groups[g] / max(total, 1):5.2f}% of all, {100 * groups[g] / max(gk, 1):5.1f}% of the kernel's  {g}")
print("the kernel's functions with the most samples:")
for name, n in kernel.most_common(top): print(f"  {100 * n / total:5.2f}%  {name}")
