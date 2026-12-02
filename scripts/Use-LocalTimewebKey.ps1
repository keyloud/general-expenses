$keyPath = Join-Path (Split-Path $PSScriptRoot -Parent) '.local/timeweb-gateway.dpapi'
if ($IsWindows -and !$env:Timeweb__ApiKey -and (Test-Path -LiteralPath $keyPath)) {
    try {
        $key = ConvertTo-SecureString (Get-Content -LiteralPath $keyPath -Raw).Trim()
        $env:Timeweb__ApiKey = [Net.NetworkCredential]::new('', $key).Password
        $key.Dispose()
    } catch {
        Write-Warning 'Не удалось прочитать локальный ключ Timeweb. Для импорта фото задайте Timeweb__ApiKey.'
    }
}
