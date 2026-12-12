# Wait for the running stage-1 job (SampleIndex.exe run) to finish, then run stage 2 on the whole library,
# install the new tool build and rebuild the index.
$log = "E:\Dev\SampleIndex\logs\stage2-run-$(Get-Date -Format yyyyMMdd-HHmm).log"
function Write-Log($m) { "[$(Get-Date -Format HH:mm:ss)] $m" | Tee-Object -FilePath $log -Append }

Write-Log "waiting for stage 1 (SampleIndex.exe) to finish"
while (Get-Process -Name SampleIndex -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "E:\Dev\SampleIndex\bin\publish\*" }) {
    Start-Sleep -Seconds 60
}
Write-Log "stage 1 finished; starting stage 2"
& {
    wsl -d Ubuntu-26.04 --cd /home/dragan/sample-analyzer -e env PYTHONUNBUFFERED=1 HF_HUB_DISABLE_TELEMETRY=1 TF_CPP_MIN_LOG_LEVEL=3 .venv-s2/bin/python -m sa.ml.stage2 --root /mnt/j/Wav
} *>&1 | ForEach-Object { "$_" } | Where-Object { $_ -notmatch 'unauthenticated|tensorflow|NUMA|numa|dlopen|StreamExecutor|gpu_device|Skipping registering|Coremltools|tflite|Tensorflow is not' } | Tee-Object -FilePath $log -Append
Write-Log "stage 2 exit code $LASTEXITCODE; installing the new SampleIndex build"
Copy-Item E:\Dev\SampleIndex\bin\publish-next\* E:\Dev\SampleIndex\bin\publish\ -Recurse -Force
& E:\Dev\SampleIndex\bin\publish\SampleIndex.exe index *>&1 | ForEach-Object { "$_" } | Tee-Object -FilePath $log -Append
Write-Log "all done"
