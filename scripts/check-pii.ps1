param(
    [switch]$StagedOnly
)

$ErrorActionPreference = "Stop"

$blockedExtensions = @(
    ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".tif", ".tiff", ".webp", ".heic",
    ".pdf", ".rxenc", ".pfx", ".pem", ".key", ".crt", ".db", ".sqlite", ".sqlite3"
)

$blockedNames = @(
    "local_settings.json",
    ".env"
)

if ($StagedOnly) {
    $files = git diff --cached --name-only --diff-filter=ACMR
} else {
    $files = git ls-files
}

if (-not $files) {
    Write-Host "[PII Check] No files to check. Passed."
    exit 0
}

$violations = @()

# Synthetic test sentinel: test files may include clearly synthetic dummy strings ONLY when marked with SYNTHETIC_TEST_DATA_ONLY
$rrnRegex = '(?<!\d)\d{6}\s*-\s*[1-4]\d{6}(?!\d)'
$mobileRegex = '(?<!\d)01[016789]-\d{3,4}-\d{4}(?!\d)'

foreach ($file in $files) {
    if (-not (Test-Path $file)) { continue }

    $ext = [System.IO.Path]::GetExtension($file).ToLowerInvariant()
    $name = [System.IO.Path]::GetFileName($file).ToLowerInvariant()

    if ($blockedExtensions -contains $ext) {
        $violations += "Blocked binary/sensitive file type: $file"
        continue
    }

    if ($blockedNames -contains $name -or $file -match '^(captures|local_data|logs|certs)/') {
        $violations += "Blocked local/config/capture path: $file"
        continue
    }

    # Skip scanning this script itself
    if ($file -replace '\\', '/' -eq 'scripts/check-pii.ps1') { continue }

    $content = Get-Content -Path $file -Raw -Encoding UTF8 -ErrorAction SilentlyContinue
    if (-not $content) { continue }

    $isSyntheticTest = ($file -replace '\\', '/' -like 'tests/*') -and ($content -match 'SYNTHETIC_TEST_DATA_ONLY')
    if ($isSyntheticTest) { continue }

    if ($content -match $rrnRegex) {
        $violations += "Potential Korean RRN pattern detected in: $file"
    }

    if ($content -match $mobileRegex) {
        $violations += "Potential phone number detected in: $file"
    }
}

if ($violations.Count -gt 0) {
    Write-Host ""
    Write-Host "==========================================================" -ForegroundColor Red
    Write-Host " [PII GUARD] COMMIT BLOCKED - Potential sensitive data!" -ForegroundColor Red
    Write-Host "==========================================================" -ForegroundColor Red
    foreach ($v in $violations) {
        Write-Host "  - $v" -ForegroundColor Yellow
    }
    Write-Host ""
    Write-Host "Remove sensitive files/data before committing to a public GitHub repository." -ForegroundColor Red
    exit 1
}

Write-Host "[PII Check] Passed ($($files.Count) files checked, 0 violations)." -ForegroundColor Green
exit 0
