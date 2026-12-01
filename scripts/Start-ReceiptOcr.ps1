#Requires -Version 7.0
param([switch]$Stop)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path $PSScriptRoot -Parent
$python = Join-Path $projectRoot '.local/ocr-venv/Scripts/python.exe'
$service = Join-Path $projectRoot 'ocr/server.py'
$healthUrl = 'http://127.0.0.1:8765/health'
$stdout = Join-Path $projectRoot 'work/paddle-ocr.out.log'
$stderr = Join-Path $projectRoot 'work/paddle-ocr.err.log'

function Get-ReceiptOcrProcess {
    # Python в виртуальном окружении Windows может запускать дочерний процесс.
    # Останавливаем только процессы с абсолютным путём к OCR этого проекта.
    Get-CimInstance Win32_Process -Filter "Name = 'python.exe'" | Where-Object {
        $_.CommandLine -and $_.CommandLine.Replace('/', '\').Contains($service.Replace('/', '\'))
    }
}

if ($Stop) {
    $processes = @(Get-ReceiptOcrProcess)
    foreach ($process in $processes) {
        Stop-Process -Id $process.ProcessId -ErrorAction SilentlyContinue
    }
    return
}

if (!(Test-Path -LiteralPath $python)) {
    throw 'Сначала установите PaddleOCR по инструкции в README.'
}

function Test-ReceiptOcr {
    try { (Invoke-RestMethod -Uri $healthUrl -TimeoutSec 1).engine -eq 'paddleocr' }
    catch { $false }
}

if (!(Test-ReceiptOcr)) {
    New-Item -ItemType Directory -Path (Split-Path $stdout -Parent) -Force | Out-Null
    $running = @(Get-ReceiptOcrProcess)
    if (!$running.Count) {
        $started = Start-Process -FilePath $python -ArgumentList @('-u', ('"' + $service + '"')) `
            -WorkingDirectory $projectRoot -WindowStyle Hidden -PassThru `
            -RedirectStandardOutput $stdout -RedirectStandardError $stderr
    }
    # Первый запуск скачивает модели и занимает дольше последующих.
    $deadline = [DateTime]::UtcNow.AddMinutes(3)
    while (!(Test-ReceiptOcr)) {
        if (($started -and $started.HasExited) -or [DateTime]::UtcNow -ge $deadline) {
            throw "PaddleOCR не запустился. Посмотрите $stderr"
        }
        Start-Sleep -Milliseconds 500
    }
}
Write-Host 'PaddleOCR готов: 127.0.0.1:8765.'
