# Compila o mysamsung Manager (Release) e abre-o.
# Uso: duplo clique em "Executar.cmd" (ou: powershell -File Executar.ps1 [filme.mkv])

$ErrorActionPreference = 'Stop'
$root = if (Test-Path (Join-Path $PSScriptRoot 'MySamsungManager.csproj')) { $PSScriptRoot } else { 'C:\Users\bluem\WORK\player\src-samsung-app-pc-manager' }
$exe  = Join-Path $root 'bin\Release\net8.0-windows\MySamsungManager.exe'

function Fail($msg) {
    Write-Host ""
    Write-Host $msg -ForegroundColor Red
    Read-Host "Carrega em Enter para fechar"
    exit 1
}

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    Fail "Não encontrei o .NET SDK (dotnet). Instala o .NET 8 SDK."
}

# O executável fica bloqueado enquanto a app está aberta: fecha-a antes de compilar.
$running = Get-Process MySamsungManager -ErrorAction SilentlyContinue
if ($running) {
    Write-Host "A fechar o mysamsung Manager que está aberto..." -ForegroundColor DarkGray
    $running | ForEach-Object { $_.CloseMainWindow() | Out-Null }
    $running | Wait-Process -Timeout 6 -ErrorAction SilentlyContinue
    Get-Process MySamsungManager -ErrorAction SilentlyContinue | Stop-Process -Force
}

Write-Host "A compilar o mysamsung Manager..." -ForegroundColor Cyan
Push-Location $root
try {
    dotnet build -c Release --nologo -v quiet
    if ($LASTEXITCODE -ne 0) { Fail "A compilação falhou (ver erros acima)." }
}
finally { Pop-Location }

if (-not (Test-Path $exe)) { Fail "Não encontrei $exe" }

Write-Host "A abrir o mysamsung Manager..." -ForegroundColor Green
if ($args.Count -gt 0) { Start-Process $exe -ArgumentList ('"{0}"' -f $args[0]) }
else { Start-Process $exe }
