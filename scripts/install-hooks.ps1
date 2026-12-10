$ErrorActionPreference = "Stop"
git config core.hooksPath .githooks
Write-Host "Git pre-commit PII guard installed (.githooks/pre-commit)." -ForegroundColor Green
