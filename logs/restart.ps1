# Redo the packs analyzed under the earlier review rules, then continue the full library run.
$log = "E:\Dev\SampleIndex\logs\library-run-$(Get-Date -Format yyyyMMdd-HHmm).log"
$redo = @(
    "Black.Octopus.Sound.Melodic.Deep.House.(SCENE)-DISCOVER",
    "91V_Ambient_Trap_Vocals",
    "91V_Vocal_Hype_Shouts_&_Hooks",
    "91Vocals Deep House Elevation",
    "91Vocals House Vocal Hooks",
    "91Vocals RnDrill Vocals x Melodic Trap",
    "91Vocals Vocal Hooks Peach"
)
& {
    "== redo packs from the first run"
    wsl -d Ubuntu-26.04 --cd /home/dragan/sample-analyzer -e env PYTHONUNBUFFERED=1 .venv/bin/sa library --root /mnt/j/Wav --redo --only @redo
    & E:\Dev\SampleIndex\bin\publish\SampleIndex.exe run
} *>&1 | ForEach-Object { "$_" } | Where-Object { $_ -notmatch 'MusicExtractorSVM' } | Tee-Object -FilePath $log
