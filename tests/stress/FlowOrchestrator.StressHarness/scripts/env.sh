#!/usr/bin/env bash
# Shared settings for the stress scripts; sourced, not run. Every value can be overridden from the environment.
#
#   FO_MSSQL_CS     SQL Server connection string        (default: the fo-stress-mssql container)
#   FO_PG_CS        PostgreSQL connection string        (default: the fo-stress-pg container)
#   FO_SB_CS        Service Bus emulator connection     (default: the fo-stress-sb container)
#   FO_ARTIFACTS    output, git-ignored                 (default: <repo>/artifacts/stress)
#   FO_MIN_FREE_MB  least free host memory to start with (default: 7000;
#                   the three lanes together took 5.5 GB at their peak)
#   FO_MSSQL_PORT / FO_PG_PORT / FO_SB_PORT, FO_MSSQL_PASSWORD / FO_SB_SQL_PASSWORD  container settings
#
# The passwords are for throw-away containers bound to the local machine.
set -u
FO_SCRIPTS="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
FO_HARNESS="$(cd "$FO_SCRIPTS/.." && pwd)"
FO_REPO="$(cd "$FO_HARNESS/../../.." && pwd)"
FO_DLL="$FO_HARNESS/bin/Release/net11.0/FlowOrchestrator.StressHarness.dll"
: "${FO_ARTIFACTS:=$FO_REPO/artifacts/stress}"
: "${FO_MIN_FREE_MB:=7000}"
: "${FO_MSSQL_PORT:=14333}"
: "${FO_PG_PORT:=15432}"
: "${FO_SB_PORT:=25672}"
: "${FO_MSSQL_PASSWORD:=FoStress!2026x}"
: "${FO_SB_SQL_PASSWORD:=FoStress!2026sb}"
: "${FO_MSSQL_CS:=Server=127.0.0.1,$FO_MSSQL_PORT;User Id=sa;Password=$FO_MSSQL_PASSWORD;TrustServerCertificate=true;Max Pool Size=200}"
: "${FO_PG_CS:=Host=127.0.0.1;Port=$FO_PG_PORT;Username=fostress;Password=fostress;Maximum Pool Size=100}"
: "${FO_SB_CS:=Endpoint=sb://localhost:$FO_SB_PORT;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=SAS_KEY_VALUE;UseDevelopmentEmulator=true}"
FO_SB_CONFIG="$FO_ARTIFACTS/sb-config.json"
mkdir -p "$FO_ARTIFACTS"

# Free physical memory in MB (Windows via PowerShell, Linux via /proc/meminfo).
fo_free_mb() {
  if command -v powershell >/dev/null 2>&1; then
    powershell -NoProfile -Command '[int]((Get-CimInstance Win32_OperatingSystem).FreePhysicalMemory/1KB)' | tr -d '\r'
  else
    awk '/MemAvailable/ { printf "%d\n", $2/1024 }' /proc/meminfo
  fi
}

# Kill worker replicas a scenario left behind (normally none; a crashed coordinator can orphan them). It matches every
# harness worker on the machine, so never call it while another scenario runs.
fo_kill_workers() {
  if command -v powershell >/dev/null 2>&1; then
    powershell -NoProfile -File "$FO_SCRIPTS/kill-workers.ps1" >/dev/null 2>&1
  else
    pkill -f 'StressHarness.dll --role worker' >/dev/null 2>&1 || true
  fi
}

# Host path usable in `docker run -v` (Docker Desktop on Windows wants a Windows path).
fo_host_path() {
  if command -v cygpath >/dev/null 2>&1; then cygpath -w "$1"; else echo "$1"; fi
}
