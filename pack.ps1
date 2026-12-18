#Requires -Version 5.1
<#
    pack.ps1 — сборка «раздачи друзьям»: одна папка, один zip.
    Варианты:
      -Variant full (по умолчанию) — cloudflared.exe внутри: ничего дозакачивать не надо.
      -Variant lite                — один exe; cloudflared харнесс скачает сам при первом туннеле.
    Что получается в dist\QwenMicroHarness-<variant>\:
      QwenMicroHarness.exe   self-contained win-x64 (не нужен установленный .NET)
      cloudflared.exe        только в full (если найден локально)
      start.bat              двойной клик = запуск + браузер сам откроется
      README.txt             короткая инструкция
    В dist\QwenMicroHarness-win-x64-<variant>.zip — всё это вместе.
#>
param(
    [ValidateSet("full", "lite")]
    [string]$Variant = "full"
)

$ErrorActionPreference = "Stop"

$root  = $PSScriptRoot
$dist  = Join-Path $root "dist"
$stage = Join-Path $dist "QwenMicroHarness-$Variant"

if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Path $stage -Force | Out-Null

Write-Host "== publish (self-contained win-x64, single file, variant=$Variant) ==" -ForegroundColor Cyan
dotnet publish (Join-Path $root "QwenMicroHarness.csproj") `
    -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $stage
if ($LASTEXITCODE -ne 0) { throw "dotnet publish упал с кодом $LASTEXITCODE" }

# IIS-специфичное консольному дистрибутиву (Kestrel через exe) не нужно — убираем.
Remove-Item (Join-Path $stage "web.config") -ErrorAction SilentlyContinue
Remove-Item (Join-Path $stage "aspnetcorev2_inprocess.dll") -ErrorAction SilentlyContinue

if ($Variant -eq "full") {
    Write-Host "== cloudflared ==" -ForegroundColor Cyan
    $cfCandidates = @(
        "V:\Tunnel\CF\cloudflared.exe",
        (Join-Path $root "cloudflared.exe")
    )
    $cf = $cfCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
    if ($cf) {
        Copy-Item $cf $stage
        Write-Host "cloudflared взят из $cf"
    } else {
        Write-Host "cloudflared не найден локально — харнесс скачает его сам при первом туннеле" -ForegroundColor Yellow
    }
}

Write-Host "== start.bat + README ==" -ForegroundColor Cyan
@'
@echo off
rem Двойной клик = запуск харнесса; браузер откроется сам.
cd /d "%~dp0"
start "" "QwenMicroHarness.exe"
'@ | Set-Content (Join-Path $stage "start.bat") -Encoding ASCII

$readmeTail = if ($Variant -eq "full") {
    "cloudflared.exe уже внутри — туннель работает сразу, ничего докачивать не нужно."
} else {
    "Это лёгкая сборка: cloudflared.exe харнесс скачает сам при первом запуске туннеля."
}

@"
QwenMicroHarness — минималистичный агент-харнесс (инструменты: shell / read_file / write_file /
advice / webfetch).

КАК ПОЛЬЗОВАТЬСЯ
1. Двойной клик по QwenMicroHarness.exe (или start.bat). Браузер откроется сам:
   http://localhost:5077
2. Откроется окно «🔗 обмен»: вставь ссылку/конфиг от друга → «Подключиться», или
   «Найти локальную модель» (если модель стоит на этом же компьютере). Либо адрес
   любого OpenAI-совместимого сервера (http://host:port/v1, OpenRouter и т.п.).
3. Пиши в чат, что нужно сделать. У агента есть терминал и файлы на этом компьютере.
4. «🌐 туннель» в шапке — публичная ссылка на этот интерфейс; в «Обмене» → «Дать модель
   другу» кнопка провайдера (Cloudflare / Serveo) поднимает туннель к твоей модели.
   Пароль опционален: без него любой со ссылкой получит доступ к машине.

$readmeTail

ЕСЛИ ЧТО
- Останов: закрой консольное окно харнесса.
- Данные (настройки, история, логи терминалов): папка data\ рядом с exe
  (если она не пишется — %APPDATA%\QwenMicroHarness).
- Порт занят — возьмёт следующий (5078, 5079, ...), адрес будет в консольном окне.
"@ | Set-Content (Join-Path $stage "README.txt") -Encoding UTF8

Write-Host "== zip ==" -ForegroundColor Cyan
$zip = Join-Path $dist "QwenMicroHarness-win-x64-$Variant.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path (Join-Path $stage "*") -DestinationPath $zip
$size = [math]::Round((Get-Item $zip).Length / 1MB, 1)
Write-Host "ГОТОВО: $zip ($size MB, variant=$Variant)" -ForegroundColor Green
