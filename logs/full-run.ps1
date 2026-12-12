# Finish stage 1 (12 workers: memory), run stage 2 on every pack, rebuild the index (new tool build),
# then install that build as bin\publish.
$log = "E:\Dev\SampleIndex\logs\full-run-$(Get-Date -Format yyyyMMdd-HHmm).log"
& {
    & E:\Dev\SampleIndex\bin\publish-next\SampleIndex.exe run --stage2 --workers 12
    "SampleIndex run exit code $LASTEXITCODE"
} *>&1 | ForEach-Object { "$_" } |
    Where-Object { $_ -notmatch 'MusicExtractorSVM|unauthenticated|tensorflow|NUMA|numa|dlopen|StreamExecutor|gpu_device|Skipping registering|Coremltools|tflite|Tensorflow is not|Loading weights' } |
    Tee-Object -FilePath $log
Copy-Item E:\Dev\SampleIndex\bin\publish-next\* E:\Dev\SampleIndex\bin\publish\ -Recurse -Force
"installed new SampleIndex build into bin\publish" | Tee-Object -FilePath $log -Append
