@echo off
chcp 65001 >nul
title GOM TOAN BO SOURCE CODE RA 1 FILE TXT - DuyNT
color 0A

echo ==============================================================
echo   DANG QUET VA GOM TOAN BO CODE (.cs, .xaml, .csproj)...
echo ==============================================================
echo.

powershell -NoProfile -ExecutionPolicy Bypass -Command ^
    "$root = Get-Location; " ^
    "$outFile = Join-Path $root 'FULL_SOURCE_CODE.txt'; " ^
    "$exts = @('.cs', '.xaml', '.csproj', '.config'); " ^
    "$files = Get-ChildItem -Path $root -Recurse -File | Where-Object { " ^
    "    ($exts -contains $_.Extension.ToLower()) -and " ^
    "    ($_.FullName -notmatch '\\(\.vs|\.git|bin|obj|packages)\\') -and " ^
    "    ($_.Name -notmatch '\.g\.cs$|\.g\.i\.cs$|AssemblyAttributes\.cs$') " ^
    "} | Sort-Object FullName; " ^
    "$sb = New-Object System.Text.StringBuilder; " ^
    "[void]$sb.AppendLine('===================================================================='); " ^
    "[void]$sb.AppendLine('TONG HOP TOAN BO SOURCE CODE DU AN - NGAY: ' + (Get-Date -Format 'dd/MM/yyyy HH:mm:ss')); " ^
    "[void]$sb.AppendLine('TONG SO FILE: ' + $files.Count); " ^
    "[void]$sb.AppendLine('===================================================================='); " ^
    "[void]$sb.AppendLine(''); " ^
    "[void]$sb.AppendLine('--- DANH SACH CAY THU MUC FILE ---'); " ^
    "foreach ($f in $files) { " ^
    "    $rel = $f.FullName.Substring($root.Path.Length).TrimStart('\'); " ^
    "    [void]$sb.AppendLine('  + ' + $rel); " ^
    "} " ^
    "[void]$sb.AppendLine(''); " ^
    "foreach ($f in $files) { " ^
    "    $rel = $f.FullName.Substring($root.Path.Length).TrimStart('\'); " ^
    "    [void]$sb.AppendLine('===================================================================='); " ^
    "    [void]$sb.AppendLine('FILE: ' + $rel); " ^
    "    [void]$sb.AppendLine('===================================================================='); " ^
    "    $content = Get-Content -LiteralPath $f.FullName -Raw -Encoding UTF8; " ^
    "    [void]$sb.AppendLine($content); " ^
    "    [void]$sb.AppendLine(''); " ^
    "} " ^
    "[System.IO.File]::WriteAllText($outFile, $sb.ToString(), [System.Text.Encoding]::UTF8); " ^
    "Write-Host ('[THANH CONG] Da gom ' + $files.Count + ' file code vao: FULL_SOURCE_CODE.txt') -ForegroundColor Green;"

echo.
:: Tu dong mo thu muc va boi den file FULL_SOURCE_CODE.txt vua xuat
if exist "FULL_SOURCE_CODE.txt" (
    explorer /select,"%cd%\FULL_SOURCE_CODE.txt"
)

pause