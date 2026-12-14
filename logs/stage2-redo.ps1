# Redo stage 2 on every pack (speech probe + subtitle-credit filter), then rebuild the index.
# Resume after a stop: .\stage2-redo.ps1 -From "<pack folder name>"
# Only some packs: .\stage2-redo.ps1 -OnlyFile packs.txt   (one pack folder name per line, UTF-8; -From still works)
param([string]$From = "", [string]$OnlyFile = "")
$fromArgs = @(); if ($From) { $fromArgs = @("--from", $From) }
$only = @(); if ($OnlyFile) { $only = @(Get-Content -Encoding UTF8 $OnlyFile | ForEach-Object { $_.Trim() } | Where-Object { $_ }) }
if ($only) { $fromArgs += @("--only") + $only }
$log = "E:\Dev\SampleIndex\logs\stage2-redo-$(Get-Date -Format yyyyMMdd-HHmm).log"
function Write-Log($m) { "[$(Get-Date -Format HH:mm:ss)] $m" | Tee-Object -FilePath $log -Append }

Write-Log "stage 2 --redo on $(if ($only) { "$($only.Count) packs from $OnlyFile" } else { 'all packs' })$(if ($From) { " from $From" })"
& {
    wsl -d Ubuntu-26.04 --cd /home/dragan/sample-analyzer -e env PYTHONUNBUFFERED=1 HF_HUB_DISABLE_TELEMETRY=1 TF_CPP_MIN_LOG_LEVEL=3 .venv-s2/bin/python -m sa.ml.stage2 --root /mnt/j/Wav --redo @fromArgs
} *>&1 | ForEach-Object { "$_" } |
    Where-Object { $_ -notmatch 'MusicExtractorSVM|unauthenticated|tensorflow|NUMA|numa|dlopen|StreamExecutor|gpu_device|Skipping registering|Coremltools|tflite|Tensorflow is not|Loading weights|use_return_dict' } |
    Tee-Object -FilePath $log -Append
Write-Log "stage 2 exit code $LASTEXITCODE; rebuilding the index"
& E:\Dev\SampleIndex\bin\publish\SampleIndex.exe index *>&1 | ForEach-Object { "$_" } | Tee-Object -FilePath $log -Append
Write-Log "all done"
