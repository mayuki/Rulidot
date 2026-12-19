export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 HOME=/tmp/home NUGET_PACKAGES=/tmp/nuget
mkdir -p /tmp/home
up(){ cut -d' ' -f1 /proc/uptime; }
t(){ s=$(up); sh -c "$2" > /tmp/out.txt 2>&1; rc=$?; e=$(up); echo "$1: $(awk "BEGIN{print $e-$s}") s (rc=$rc)"; [ $rc -ne 0 ] && tail -5 /tmp/out.txt; }
cd /tmp
t "dotnet --version (1st)" "dotnet --version"
t "dotnet --version (2nd)" "dotnet --version"
t "dotnet new console" "dotnet new console -o app --no-restore"
cd app
t "dotnet restore" "dotnet restore"
t "dotnet build" "dotnet build --no-restore"
t "dotnet run (the app)" "dotnet bin/Debug/net10.0/app.dll"
t "dotnet build --no-incremental" "dotnet build --no-restore --no-incremental"
