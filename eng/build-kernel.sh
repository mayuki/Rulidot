#!/usr/bin/env bash
# Builds the repository's kernel, kernel/unkernel.link, from source: upstream unkernel at the commit pinned in
# upstream/manifest.json (kernel.commit) with kernel/patches/*.patch applied, built by upstream's own
# kernel/build.sh (the UP kernel, and the SMP kernel that several CPUs run) with the tools of Rilica (rilica.commit),
# which clang leaves LLVM bitcode for and which links it. The file has both links, and the base initramfs (kwbox
# rebuilt, init and rc patched, X.Org labels updated), command line and data disk template of the pinned release
# (release.bundle, fetched by eng/fetch-unkernel.sh). The script then records the file's SHA-256 and the kernel's
# banner in upstream/manifest.json. Run eng/update-kernel.sh after it, which compiles the links to CIL
# (kernel/unkernel.cil.dll and unkernel.smp.cil.dll), and commit kernel/ and upstream/manifest.json.
#
#   eng/build-kernel.sh --binder [WORK]    Build Rulidroid's pinned Linux 7.3 kernel separately (kernel/SOURCE.md)
#   eng/build-kernel.sh [WORK]    WORK: where upstream is cloned and built (default: artifacts/kernel-build)
#
# eng/kernel-modules generates the C by which the kernel calls its CPU, from the patched include/kw_emu.h, and by which
# the host speaks with the kernel's C# modules. Upstream's KWEMU and KWEMU_SMP select archives of it. Zig 0.16 is used
# only as the C cross-compiler for the guest's kwbox.
#
# Linux only. It needs the .NET SDK, Zig 0.16 (zig on PATH or ZIG), tar, clang >= 21, ld.lld and the llvm-* tools, all of
# one version of LLVM that Rilica reads (22 or older), gcc, make, flex, bison, bc, perl, python3, git and curl. The same
# clang, with ld.lld, also builds the kernel's vDSO, which is the guest's code and so AArch64 (kernel/patches, 0010):
# LLVM's release binaries and the distributions' packages have that target. Nothing is installed outside WORK and
# artifacts/. The first run fetches Linux into WORK/unkernel/vendor (which may be a link to another upstream
# checkout's) and compiles it twice, about 14 minutes on 4 cores. The same sources with the same toolchain give the
# same kernel (upstream's kernel/build.sh, "Kernels are reproducible").
#
# The kernel's release (uname -r) carries the commit it was built from, e.g. 7.4.0-rulidot-g0904ee5f1a2b
# (see LOCALVERSION below).
#
# Environment: UNKERNEL_REPO, where upstream is fetched from (default: the manifest's "upstream"; a local clone
# works); RILICA_DIR, a checkout of Rilica to use in place of the pinned commit; LOCALVERSION, the suffix of the
# kernel's release (default: the commit); and what upstream's kernel/build.sh reads (JOBS, LINUX_REPO, ...).
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
if [[ ${1:-} == --binder ]]; then
  # The Android guest still needs the earlier WebAssembly toolchain and CPU ABI.
  exec "$root/src/Rulidroid/api34/kernel.sh" --build-linux "$(realpath -m "${2:-$root/artifacts/android/kernel-build}")"
fi
manifest="$root/upstream/manifest.json"
work="$(realpath -m "${1:-$root/artifacts/kernel-build}")"
src="$work/unkernel"
out="$root/kernel/unkernel.link"

commit=$(sed -n '/^  "kernel": {/,/^  }/s/.*"commit": "\([0-9a-f]\{40\}\)".*/\1/p' "$manifest")
repo="${UNKERNEL_REPO:-$(sed -n 's/.*"upstream": "\(.*\)".*/\1/p' "$manifest")}"
[[ -n "$commit" && -n "$repo" ]] || { echo "upstream/manifest.json: no kernel.commit (40 hex digits) or upstream" >&2; exit 1; }

# Upstream at the commit, as it is there (vendor/ is ignored by its .gitignore and stays), then Rulidot's patches
if [[ ! -e "$src/.git" ]]; then
  mkdir -p "$src"
  git -C "$src" init -q
fi
if ! git -C "$src" cat-file -e "$commit^{commit}" 2>/dev/null; then
  echo "fetching $repo at $commit"
  git -C "$src" fetch -q --depth 1 "$repo" "$commit"
fi
git -C "$src" -c advice.detachedHead=false checkout -q -f --detach "$commit"
git -C "$src" clean -q -fd -e /vendor
# (A patch that adds one of Linux's patches carries that patch's context lines, which git apply would call whitespace
# errors.)
for patch in "$root"/kernel/patches/*.patch; do
  echo "applying ${patch#"$root"/}"
  git -C "$src" apply --whitespace=nowarn "$patch"
done

# Build the guest multicall binary from the same release as the initramfs.
release=$(sed -n '/^  "release": {/,/^  }/s/.*"commit": "\([0-9a-f]\{40\}\)".*/\1/p' "$manifest")
[[ -n "$release" ]] || { echo "upstream/manifest.json: missing release.commit" >&2; exit 1; }
if ! git -C "$src" cat-file -e "$release^{commit}" 2>/dev/null; then
  git -C "$src" fetch -q --depth 1 "$repo" "$release"
fi
parts="$work/release-parts"
mkdir -p "$parts"
"$root/eng/build-kwbox.sh" "$src" "$release" "$parts/kwbox"

# Upstream's build applies its series to Linux once and keeps the tree (the branch kw-arm64-user). After a bump
# that changes the series, or with a tree this script did not make, the branch is set aside so that the series is
# applied again: a kernel must not come from another commit's tree.
ksrc="$src/vendor/src/linux-wasm-kernel"
series=$(cd "$src/kernel/patches/linux" && cat series $(cat series) | sha256sum | cut -d' ' -f1)
if [[ -e "$ksrc/.git" ]] && git -C "$ksrc" rev-parse -q --verify kw-arm64-user >/dev/null &&
  [[ "$(git -C "$ksrc" config --get rulidot.series || true)" != "$series" ]]; then
  echo "the Linux tree in $ksrc was made from another patch series: applying this commit's again"
  git -C "$ksrc" reset -q --hard
  git -C "$ksrc" -c advice.detachedHead=false checkout -q --detach
  git -C "$ksrc" branch -q -M kw-arm64-user kw-arm64-user-old
fi

# Rilica: the pinned commit, built, and the directory of tools that Kbuild runs (clang to bitcode, `rilica ld`)
dotnet build "$root/eng/kernel-modules" -c Release
tool=(dotnet "$root/eng/kernel-modules/bin/Release/net10.0/KernelModules.dll")
rilica=$(cd "$root" && "${tool[@]}" --rilica)
{ read -r rilica_dir; read -r rilica_dll; read -r rilica_version; } <<< "$rilica"
RILICA="dotnet $rilica_dll" "$rilica_dir/eng/kbuild/setup-toolchain.sh" "$work/toolchain"

# What the kernel calls its CPU by, and its host the modules. Linux links archives twice, so use a library for each
# variant, with the features required by the SMP kernel's shared memory.
glue="$work/glue"
mkdir -p "$glue/up" "$glue/smp"
"${tool[@]}" --emit-glue "$src/include/kw_emu.h" "$glue/glue.c"
cc=("$work/toolchain/clang" --target=wasm64-unknown-unknown -O2 -ffreestanding -fno-builtin -nostdlib -Wall -Werror -I "$src/include" -c "$glue/glue.c")
"${cc[@]}" -o "$glue/up/glue.o"
"${cc[@]}" -matomics -mbulk-memory -o "$glue/smp/glue.o"
for variant in up smp; do
  rm -f "$glue/$variant/libglue.a"
  "$work/toolchain/llvm-ar" rcsD "$glue/$variant/libglue.a" "$glue/$variant/glue.o"
done
# The build's number in the kernel's banner (#<12 hex digits>, which a snapshot is matched against). Upstream
# makes it of the kernel tree and of kwemu's sources, which are not in this kernel: here it is made of upstream's
# commit, Rulidot's patches to it, the Linux patch series, the compiler, Rilica and the generated C, so that it is
# another than that of a kernel with kwemu from the same commit, and the same for the same sources
export KBUILD_BUILD_VERSION="${KBUILD_BUILD_VERSION:-$({
  echo "unkernel $commit"
  echo "series $series"
  cat "$root"/kernel/patches/*.patch | sha256sum
  clang --version | head -1
  echo "rilica $rilica_version"
  sha256sum < "$glue/glue.c"
} | sha256sum | cut -c1-12)}"
# The kernel's release (uname -r, and the banner's "Linux version ...") names the commit of this repository it was
# built from: 7.4.0-rulidot-g<12 hex digits of HEAD>, with -dirty when the kernel's sources here (kernel/patches,
# kernel/modules, eng/kernel-modules, this script) differ from HEAD. Not Rulidot's version: that is decided when a release is
# made, after the kernel was built and committed, and a kernel goes into several releases unchanged. Linux appends
# it to its version in place of the "+" it appends without one (CONFIG_LOCALVERSION_AUTO is off). LOCALVERSION in
# the environment takes precedence, even empty (for 7.4.0 alone).
if [[ -z "${LOCALVERSION+set}" ]]; then
  LOCALVERSION="-rulidot-g$(git -C "$root" rev-parse --short=12 HEAD)"
  git -C "$root" diff --quiet HEAD -- kernel/patches kernel/modules eng/kernel-modules eng/build-kernel.sh || LOCALVERSION+="-dirty"
fi
export LOCALVERSION
echo "kernel release: <Linux version>$LOCALVERSION"
# The kernel tree when it is missing, then both kernels of it. Upstream's script runs the tools given here as they are
# (kernel/patches, 0028). No base initramfs is built here, so it makes no bundle.
(cd "$src" && export KW_TOOLCHAIN="$work/toolchain" KOUT="$work/kernel" KOUT_SMP="$work/kernel-smp" \
  KWEMU="$glue/up/libglue.a" KWEMU_SMP="$glue/smp/libglue.a" &&
  kernel/build.sh kernel && kernel/build.sh smp)
git -C "$ksrc" config rulidot.series "$series"

# The pinned release's bundle, for the parts of it that go with the distro images of that release
bundle="$work/upstream-unkernel.wasm"
want=$(sed -n '/^    "bundle": {/,/}/s/.*"sha256": "\(.*\)".*/\1/p' "$manifest")
if [[ ! -f "$bundle" ]] || [[ "$(sha256sum "$bundle" | cut -d' ' -f1)" != "$want" ]]; then
  "$root/eng/fetch-unkernel.sh" "$bundle"
fi

# The release bundle's base initramfs, command line and data disk template, out of its custom sections
python3 -I "$root/eng/guest-init/prepare.py" "$bundle" "$parts/kwbox" "$parts"

cp "$work/kernel/vmlinux" "$parts/unkernel"
cp "$work/kernel-smp/vmlinux" "$parts/unkernel.smp"
echo "packing ${out#"$root"/}"
"${tool[@]}" --pack "$parts" "$out"

# The banner as init/version-timestamp.c makes it
define() { sed -n "s/^#define $1[[:space:]]*\"\(.*\)\"\$/\1/p" "$work/kernel/include/generated/$2.h"; }
banner="Linux version $(define UTS_RELEASE utsrelease) ($(define LINUX_COMPILE_BY compile)@$(define LINUX_COMPILE_HOST compile)) ($(define LINUX_COMPILER compile)) $(define UTS_VERSION utsversion)"
sha=$(sha256sum "$out" | cut -d' ' -f1)
escaped=$(printf '%s' "$banner" | sed 's/[&|\]/\\&/g')
sed -i "/^  \"kernel\": {/,/^  }/{s|\"sha256\": \".*\"|\"sha256\": \"$sha\"|;s|\"linuxBanner\": \".*\"|\"linuxBanner\": \"$escaped\"|}" "$manifest"
echo "built ${out#"$root"/}: $(stat -c %s "$out") bytes, SHA-256 $sha"
echo "  $banner"
echo "upstream/manifest.json has both; now run eng/update-kernel.sh (kernel/unkernel.cil.dll, unkernel.smp.cil.dll)"
