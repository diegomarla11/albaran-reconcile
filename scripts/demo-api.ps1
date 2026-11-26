param([string]$BaseUrl = 'http://127.0.0.1:5074')

$ErrorActionPreference = 'Stop'
$base = $BaseUrl.TrimEnd('/')
$csv = Join-Path $PSScriptRoot '../src/Albaran.Demo/wwwroot/samples/recepcion-40.csv'
$uri = "$base/api/receipts/import"

1..2 | ForEach-Object {
    $response = Invoke-RestMethod -Uri $uri -Method Post -ContentType 'text/csv; charset=utf-8' -InFile $csv
    "Petición ${_} · $($response.status) · $($response.message)"
}

$order = (Invoke-RestMethod "$base/api/orders/PED-2026-014").order
"Saldo final · $($order.ordered) pedidas · $($order.received) recibidas · $($order.pending) pendientes"
