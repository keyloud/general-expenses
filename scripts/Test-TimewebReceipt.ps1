#Requires -Version 7.0
param(
    [string]$Photo = (Join-Path $PSScriptRoot '../work/timeweb-synthetic-receipt.jpg'),
    [switch]$LowThinking,
    [ValidateRange(1, 16384)]
    [int]$MaxTokens = 8192
)

$ErrorActionPreference = 'Stop'
$file = Get-Item -LiteralPath $Photo
$mime = switch ($file.Extension.ToLowerInvariant()) {
    '.jpg'  { 'image/jpeg' }
    '.jpeg' { 'image/jpeg' }
    '.png'  { 'image/png' }
    default { throw 'Выберите фото в формате JPEG или PNG.' }
}
$keyPath = Join-Path $PSScriptRoot '../.local/timeweb-gateway.dpapi'
$key = if (Test-Path -LiteralPath $keyPath) {
    ConvertTo-SecureString (Get-Content -LiteralPath $keyPath -Raw).Trim()
} else {
    Read-Host 'Введите ключ Timeweb AI Gateway' -AsSecureString
}

$templatePath = Join-Path $PSScriptRoot '../backend/ReceiptRecognitionRequest.json'
$payload = Get-Content -LiteralPath $templatePath -Raw | ConvertFrom-Json -AsHashtable
$image = [Convert]::ToBase64String([IO.File]::ReadAllBytes($file.FullName))
$payload.messages[0].content[1].image_url.url = "data:$mime;base64,$image"
$payload.max_tokens = $MaxTokens

if ($LowThinking) {
    $payload.thinking = @{ type = 'adaptive' }
    $payload.output_config = @{ effort = 'low' }
}

$timer = [Diagnostics.Stopwatch]::StartNew()
$reply = Invoke-RestMethod -Method Post -Uri 'https://api.timeweb.ai/v1/chat/completions' `
    -Authentication Bearer -Token $key -MaximumRedirection 0 -TimeoutSec 300 `
    -ContentType 'application/json; charset=utf-8' -Body ($payload | ConvertTo-Json -Depth 15 -Compress)
$timer.Stop()
$choice = $reply.choices[0]
Write-Host ('Время: {0:N2} с. Токены: {1} входных, {2} выходных.' -f
    $timer.Elapsed.TotalSeconds, $reply.usage.prompt_tokens, $reply.usage.completion_tokens)
$reasoningTokens = $reply.usage.completion_tokens_details.reasoning_tokens
if ($null -eq $reasoningTokens) {
    Write-Host 'Gateway не указал число токенов рассуждения.'
} else {
    Write-Host "Токены рассуждения: $reasoningTokens."
    if (!$LowThinking -and $reasoningTokens -gt 0) {
        Write-Warning 'Модель сгенерировала токены рассуждения при thinking: disabled.'
    }
}
if ($choice.finish_reason -ne 'stop') { throw "Ответ не завершён: $($choice.finish_reason)." }
$receipt = $choice.message.content | ConvertFrom-Json -AsHashtable
$receipt | ConvertTo-Json -Depth 8
