# Compila tudo do projeto mysamsung e põe-no a correr:
#   1) app da TV — empacota, instala na TV e abre-a   (..\src-samsung-app\Instalar.ps1)
#   2) app do PC — compila e abre o mysamsung Manager  (Executar.ps1)
# Uso: duplo clique no atalho "mysamsung (compilar tudo)" no ambiente de trabalho.

$ErrorActionPreference = 'Stop'
$pc = if (Test-Path (Join-Path $PSScriptRoot 'MySamsungManager.csproj')) { $PSScriptRoot } else { 'C:\Users\bluem\WORK\player\src-samsung-app-pc-manager' }
$tv = Join-Path (Split-Path $pc -Parent) 'src-samsung-app'

Write-Host "=== 1/2  App da TV ===" -ForegroundColor Magenta
& powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $tv 'Instalar.ps1')
if ($LASTEXITCODE -ne 0) {
    Write-Host "A instalação na TV falhou — continuo com a app do PC." -ForegroundColor Yellow
}

Write-Host ""
Write-Host "=== 2/2  App do PC ===" -ForegroundColor Magenta
& powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $pc 'Executar.ps1')
