#!/bin/busybox sh
# Rulidot's container agent, its part that goes by tar: what the host runs over kwtty, as root on the base initramfs,
# for a container's root that is unpacked (for containers made before, and layers that could not be made erofs images)
# and for copying into and out of a container that is not running. The rest of the agent, what a container's start
# does, is rulidoc (rulidoc.c beside this: docs/containers.md, The guest agent). /data is the container's disk; the
# root is at /data/rootfs.
#
#   agent whiteouts               "d PATH" removes PATH, "o DIR" empties DIR, "r PATH" removes a whiteout file (stdin)
#   agent unpack                  unpacks a layer's tar from stdin over the root
#   agent mark IMAGE-ID           records that the root is unpacked from that image
#   agent extract PATH            extracts a tar from stdin into the root's PATH, made if missing (the container not running)
#   agent archive PATH            a tar of the root's PATH on stdout, exit 3 if there is none (the container not running)
#   agent stat PATH               "SIZE MODE-HEX MTIME" of the root's PATH, then its link target (the container not running)
bb=/bin/busybox
R=/data/rootfs

case $1 in
whiteouts)
	cd "$R" || exit 1
	while IFS= read -r line; do
		p=./${line#? }
		case $line in
		"d "* | "r "*) $bb rm -rf -- "$p" ;;
		"o "*)
			if [ -d "$p" ] && [ ! -L "$p" ]; then
				for f in "$p"/* "$p"/.[!.]* "$p"/..?*; do
					if [ -e "$f" ] || [ -L "$f" ]; then $bb rm -rf -- "$f"; fi
				done
			fi
			;;
		esac
	done
	;;
unpack)
	$bb mkdir -p "$R" && exec $bb tar -x -f - -C "$R"
	;;
mark)
	$bb rm -f /data/kw-image && $bb sync && echo "$2" > /data/kw-image && $bb sync
	;;
extract)
	$bb mkdir -p "$R$2" || exit 1
	exec $bb tar -x -f - -C "$R$2"
	;;
archive)
	p=${2%/}
	[ -n "$p" ] || p=/
	[ -e "$R$p" ] || [ -L "$R$p" ] || exit 3
	if [ "$p" = / ]; then cd "$R" && exec $bb tar -c -f - .; fi
	cd "$R${p%/*}/" && exec $bb tar -c -f - "${p##*/}"
	;;
stat)
	[ -e "$R$2" ] || [ -L "$R$2" ] || exit 1
	$bb stat -c '%s %f %Y' -- "$R$2" && { $bb readlink -- "$R$2" || true; }
	;;
*)
	echo "agent: unknown command $1" >&2
	exit 2
	;;
esac
