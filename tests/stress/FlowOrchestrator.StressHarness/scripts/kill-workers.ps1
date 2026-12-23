# Stops any stress-harness worker replica still running (Windows counterpart of the pkill in env.sh).
Get-CimInstance Win32_Process -Filter "Name='dotnet.exe'" |
    Where-Object { $_.CommandLine -like '*StressHarness*--role worker*' } |
    ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
