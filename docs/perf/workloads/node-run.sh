up(){ cut -d' ' -f1 /proc/uptime; }
s=$(up); node -e 0; e=$(up); echo "node -e 0 (1st): $(awk "BEGIN{print $e-$s}") s"
s=$(up); node -e 0; e=$(up); echo "node -e 0 (2nd): $(awk "BEGIN{print $e-$s}") s"
s=$(up); node --version >/dev/null; e=$(up); echo "node --version: $(awk "BEGIN{print $e-$s}") s"
s=$(up); node /b/node-bench.js; e=$(up); echo "bench.js whole: $(awk "BEGIN{print $e-$s}") s"
s=$(up); node /b/node-bench.js >/dev/null; e=$(up); echo "bench.js whole (2nd): $(awk "BEGIN{print $e-$s}") s"
s=$(up); npm --version >/dev/null 2>&1; e=$(up); echo "npm --version: $(awk "BEGIN{print $e-$s}") s"
