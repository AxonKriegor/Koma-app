<#
  Publica Koma, lo firma y arma el instalador (fase 8, D-07). Solo para compilar: la app nunca ejecuta .ps1.

    scripts\publish.ps1                todo: dist\ firmado + installer\Output\Koma-<versión>-setup.exe
    scripts\publish.ps1 -Release       además sube la versión a GitHub (repositorio público de versiones), de donde Koma
                                       se actualiza; exige el certificado de Certum
    scripts\publish.ps1 -NoInstaller   solo dist\ (publicado, firmado y verificado)
    scripts\publish.ps1 -SelfSigned    con el certificado propio CN=Koma (pruebas en este equipo; Smart App Control lo bloquea)

  Compilación en GitHub Actions (.github\workflows\compilar.yml del repositorio público), donde firma SignPath:
    scripts\publish.ps1 -Unsigned -NoInstaller [-MsixPublisher <sujeto>]
                                       dist\ sin firmar; con -MsixPublisher también Koma-menu.msix (sin firmar) con ese
                                       editor, que tiene que ser exactamente el sujeto del certificado que lo firmará
    scripts\publish.ps1 -Unsigned -UseDist
                                       el instalador (sin firmar) desde el dist\ que ya está, con los archivos firmados
    scripts\publish.ps1 -NotesFile <archivo>
                                       solo escribe las notas de la versión (la sección del CHANGELOG) en ese archivo

  Certificado (paso 2):
    - Certum (Open Source Code Signing en la nube, SimplySign): la clave está en la nube de Certum. Con SimplySign Desktop
      abierto y la sesión iniciada (el código de la app SimplySign del celular), el certificado aparece en
      CurrentUser\My y signtool lo usa como cualquier otro. Se elige solo si hay uno de Certum conectado; si hay varios,
      -CertThumbprint <huella> (o la variable KOMA_CERT_SHA1) dice cuál.
    - Sin ninguno conectado, se usa el certificado propio CN=Koma (se crea la primera vez), con un aviso: sirve para
      probar en este equipo, no para repartir.
    Con Certum se firma con sello de tiempo (-TimestampUrl, el de Certum por omisión): la firma sigue valiendo después de
    que el certificado venza.

  Pasos:
    1. Publica src\Koma.App autocontenido win-x64 en dist\ (sin .pdb). ReadyToRun solo compila el código propio: las DLL
       de paquetes NuGet van tal cual, con la firma de su autor (Koma.App.csproj, KomaReadyToRunSoloPropio).
    2. Elige el certificado (arriba).
    3. Firma Koma.exe y las DLL propias y, con Certum, también las .exe/.dll de terceros que su autor publica sin firma
       (Smart App Control bloquea cualquier archivo sin firma reconocida). Lo que ya viene firmado no se toca.
    4. Arma Koma-menu.msix (paquete sparse del menú de Windows 11, installer\sparse) con la versión de Directory.Build.props,
       el editor del certificado y los logos de src\Koma.UI\Assets\Logo\png, y lo firma.
    5. Verifica las firmas y prueba el exe publicado con --selftest.
    6. Compila installer\Koma.iss con Inno Setup 6; Inno Setup firma el instalador y el desinstalador con la misma orden.
    7. (-Release) Sube el código a Koma-app (scripts\codigo-publico.ps1) y crea la versión
       vX.Y.Z en Koma-releases con las notas del CHANGELOG y el instalador adjunto. La clave de
       GitHub es la que Git ya tiene guardada (Administrador de credenciales de Windows) o la variable GITHUB_TOKEN.

  Sobre la verificación con el certificado propio: da «Valid» solo cuando Windows confía en él. El instalador agrega
  Koma.cer a LocalMachine\TrustedPeople (tarea del menú de Windows 11). Antes de eso Windows contesta «UnknownError»
  (raíz no confiable) aunque la firma esté bien; se acepta solo si el firmante es CN=Koma con la huella de este equipo y
  todavía no está en TrustedPeople. Con Certum se exige «Valid» en todo.
#>
[CmdletBinding()]
param(
    [switch]$NoInstaller,
    [switch]$Strict,
    [switch]$SelfSigned,
    [switch]$Release,
    [string]$CertThumbprint = $env:KOMA_CERT_SHA1,
    [string]$TimestampUrl = 'http://time.certum.pl',
    [string]$ReleaseRepo = 'AxonKriegor/Koma-releases',
    [switch]$Unsigned,
    [switch]$UseDist,
    [string]$MsixPublisher,
    [string]$NotesFile
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$dist = Join-Path $root 'dist'
$installer = Join-Path $root 'installer'
$logoPng = Join-Path $root 'src\Koma.UI\Assets\Logo\png'
$codeSigningOid = '1.3.6.1.5.5.7.3.3'

function Step([string]$text) { Write-Host "`n== $text" -ForegroundColor Cyan }

if ($Release -and $NoInstaller) { throw '-Release necesita el instalador: quita -NoInstaller.' }
if ($Release -and $SelfSigned) { throw '-Release no se puede con -SelfSigned: lo que se reparte va firmado con Certum.' }
if ($Unsigned -and ($Release -or $SelfSigned -or $PSBoundParameters.ContainsKey('CertThumbprint'))) {
    throw '-Unsigned no firma nada: no va con -Release, -SelfSigned ni -CertThumbprint.'
}
if ($UseDist -and -not $Unsigned) { throw '-UseDist es para la compilación de GitHub Actions: va con -Unsigned.' }

# ---- Versión: solo sale de Directory.Build.props (así no hay instaladores 0.0.0) ----
[xml]$props = Get-Content (Join-Path $root 'Directory.Build.props') -Raw -Encoding UTF8
$version = @($props.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ }) | Select-Object -First 1
if (-not $version -or $version -notmatch '^\d+\.\d+\.\d+$') { throw "No hay una <Version> x.y.z en Directory.Build.props (encontré «$version»)." }
Write-Host "Koma $version"

# ---- Notas de la versión (para -Release): la sección del CHANGELOG, con las líneas cortadas unidas ----
function Get-ReleaseNotes {
    $lines = Get-Content (Join-Path $root 'CHANGELOG.md') -Encoding UTF8
    $start = -1
    for ($i = 0; $i -lt $lines.Count; $i++) {
        if ($lines[$i] -match ('^## \[' + [regex]::Escape($version) + '\]')) { $start = $i + 1; break }
    }
    if ($start -lt 0) { throw "CHANGELOG.md no tiene la sección «## [$version]»." }
    $out = New-Object System.Collections.Generic.List[string]
    for ($i = $start; $i -lt $lines.Count -and $lines[$i] -notmatch '^## '; $i++) {
        $line = $lines[$i]
        # Continuación de una viñeta (sangrada, sin viñeta propia): va en la misma línea.
        if ($line -match '^\s{2,}\S' -and $line -notmatch '^\s*[-*]\s' -and $out.Count -gt 0 -and $out[$out.Count - 1].Trim()) {
            $out[$out.Count - 1] = $out[$out.Count - 1] + ' ' + $line.Trim()
        }
        else { $out.Add($line) }
    }
    return ($out -join "`n").Trim()
}
if ($NotesFile) {
    [IO.File]::WriteAllText($NotesFile, (Get-ReleaseNotes) + "`n", (New-Object Text.UTF8Encoding($false)))
    Write-Host "Notas de $version en $NotesFile"
    return
}
if ($Release) { $notes = Get-ReleaseNotes }

# ---- Herramientas ----
$dotnet = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'
if (-not (Test-Path $dotnet)) { $dotnet = 'dotnet' }
# signtool y makeappx: del paquete NuGet Microsoft.Windows.SDK.BuildTools o, si no está, del Windows SDK instalado.
$sdkTools = Join-Path $env:USERPROFILE '.nuget\packages\microsoft.windows.sdk.buildtools'
$toolsDir = Join-Path $sdkTools '10.0.26100.1742\bin\10.0.26100.0\x64'
if (-not (Test-Path (Join-Path $toolsDir 'signtool.exe'))) {
    $kits = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    $found = @(Get-ChildItem $sdkTools, $kits -Recurse -Filter makeappx.exe -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match '\\x64\\' -and (Test-Path (Join-Path $_.DirectoryName 'signtool.exe')) } |
        Sort-Object FullName -Descending) | Select-Object -First 1
    if ($found) { $toolsDir = $found.DirectoryName }
    elseif (-not $Unsigned -or $MsixPublisher) {
        throw "No encuentro signtool.exe ni makeappx.exe (paquete NuGet Microsoft.Windows.SDK.BuildTools en $sdkTools, o el Windows SDK)."
    }
}
$signtool = Join-Path $toolsDir 'signtool.exe'
$makeappx = Join-Path $toolsDir 'makeappx.exe'
$iscc = Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'
if (-not (Test-Path $iscc)) { $iscc = Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe' }
if (-not $NoInstaller -and -not (Test-Path $iscc)) { throw 'No encuentro Inno Setup 6 (ni en Programs del usuario ni en Program Files).' }

# ---- 2 (antes de compilar, para fallar rápido). Certificado ----
function Test-CodeSigning($c) {
    $c.HasPrivateKey -and $c.NotBefore -le (Get-Date) -and $c.NotAfter -gt (Get-Date) -and
    @($c.EnhancedKeyUsageList | Where-Object { $_.ObjectId -eq $codeSigningOid }).Count -gt 0
}
$ownSubject = 'CN=Koma'
$cert = $null
if (-not $SelfSigned -and -not $Unsigned) {
    if ($CertThumbprint) {
        $wanted = ($CertThumbprint -replace '[^0-9A-Fa-f]', '').ToUpperInvariant()
        $cert = Get-ChildItem Cert:\CurrentUser\My | Where-Object { $_.Thumbprint -eq $wanted } | Select-Object -First 1
        if (-not $cert) {
            throw "No encuentro el certificado $wanted en CurrentUser\My. Abre SimplySign Desktop e inicia sesión: el certificado de Certum aparece en Windows solo mientras estás conectado."
        }
        if (-not (Test-CodeSigning $cert)) { throw "El certificado $wanted no sirve para firmar código (vencido, sin clave conectada o sin el uso «firma de código»)." }
    }
    else {
        $certum = @(Get-ChildItem Cert:\CurrentUser\My | Where-Object { $_.Issuer -match 'Certum' -and (Test-CodeSigning $_) })
        if ($certum.Count -gt 1) {
            $list = ($certum | ForEach-Object { "  $($_.Thumbprint)  $($_.Subject)  (vence $($_.NotAfter.ToString('dd-MM-yyyy')))" }) -join "`n"
            throw "Hay varios certificados de Certum; elige uno con -CertThumbprint:`n$list"
        }
        if ($certum.Count -eq 1) { $cert = $certum[0] }
    }
}
$commercial = $null -ne $cert
if (-not $commercial -and -not $Unsigned) {
    if ($Release) { throw 'No hay un certificado de Certum conectado. Abre SimplySign Desktop, inicia sesión y vuelve a ejecutar.' }
    if (-not $SelfSigned) {
        Write-Host 'Sin certificado de Certum conectado: se firma con el certificado propio CN=Koma.' -ForegroundColor Yellow
        Write-Host 'Sirve para probar en este equipo; en uno con Smart App Control, Koma quedará bloqueado.' -ForegroundColor Yellow
    }
    $cert = Get-ChildItem Cert:\CurrentUser\My |
        Where-Object { $_.Subject -eq $ownSubject -and $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date).AddDays(30) } |
        Sort-Object NotAfter -Descending | Select-Object -First 1
    if (-not $cert) {
        Write-Host 'El certificado propio no existe: se crea (firma de código, 10 años).'
        $cert = New-SelfSignedCertificate -Type Custom -Subject $ownSubject -KeyUsage DigitalSignature -FriendlyName 'Koma (firma de código)' `
            -CertStoreLocation Cert:\CurrentUser\My -NotAfter (Get-Date).AddYears(10) `
            -TextExtension @("2.5.29.37={text}$codeSigningOid", '2.5.29.19={text}')
    }
}
$thumb = if ($cert) { $cert.Thumbprint } else { $null }

# ---- 1. Publicar ----
if ($UseDist) {
    Step '1/6 dist\ ya publicado (-UseDist)'
    if (-not (Test-Path (Join-Path $dist 'Koma.exe'))) { throw 'Con -UseDist tiene que existir dist\Koma.exe.' }
}
else {
    Step '1/6 Publicando Koma.App (autocontenido win-x64, ReadyToRun)'
    if (Test-Path $dist) { Remove-Item $dist -Recurse -Force }
    & $dotnet publish (Join-Path $root 'src\Koma.App\Koma.App.csproj') -c Release -r win-x64 --self-contained true `
        -p:PublishReadyToRun=true -o $dist --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'Falló dotnet publish.' }
    Get-ChildItem $dist -Filter *.pdb -Recurse | Remove-Item -Force
}
if (-not (Test-Path (Join-Path $dist 'Koma.exe'))) { throw 'dotnet publish no dejó Koma.exe en dist\.' }
# El reproductor de Series (D-17) necesita los nativos de libvlc (VideoLAN.LibVLC.Windows, solo x64). Vienen firmados por
# VideoLAN y no se tocan; el instalador los copia con el resto de dist\ (recursesubdirs).
if (-not (Test-Path (Join-Path $dist 'libvlc\win-x64\libvlc.dll'))) { throw 'dotnet publish no dejó libvlc\win-x64 en dist\.' }

Step '2/6 Certificado'
if ($Unsigned) {
    Write-Host 'Sin firmar (-Unsigned): la firma la pone SignPath después.'
}
elseif ($commercial) {
    Write-Host "Certum: $($cert.Subject)"
}
else {
    Write-Host "Propio: $($cert.Subject)"
    # La parte pública, para que el instalador la agregue a TrustedPeople (menú de Windows 11).
    Export-Certificate -Cert $cert -FilePath (Join-Path $dist 'Koma.cer') -Type CERT | Out-Null
}
if ($cert) { Write-Host "Huella $thumb, vence $($cert.NotAfter.ToString('dd-MM-yyyy'))" }

# La orden de signtool, también para Inno Setup. Con Certum, con sello de tiempo.
$signArgs = @('sign', '/fd', 'SHA256', '/sha1', $thumb, '/s', 'My', '/d', 'Koma')
if ($commercial) { $signArgs += @('/tr', $TimestampUrl, '/td', 'SHA256') }

function Sign([string[]]$files) {
    # De a varios (la línea de órdenes tiene un largo máximo); el sellado de tiempo a veces falla una vez: se reintenta.
    for ($i = 0; $i -lt $files.Count; $i += 40) {
        $chunk = $files[$i..([Math]::Min($i + 39, $files.Count - 1))]
        for ($try = 1; $try -le 3; $try++) {
            & $signtool @signArgs /q @chunk
            if ($LASTEXITCODE -eq 0) { break }
            if ($try -eq 3) { throw "signtool no pudo firmar: $($chunk -join ', ')" }
            Write-Host "  signtool falló (intento $try); se reintenta en 5 s…" -ForegroundColor Yellow
            Start-Sleep -Seconds 5
        }
    }
}

# ---- 3. Firmar ----
Step '3/6 Firmando'
$own = @(Get-ChildItem $dist -File | Where-Object { $_.Name -eq 'Koma.exe' -or $_.Name -eq 'Koma.dll' -or $_.Name -like 'Koma.*.dll' } | Sort-Object Name)
if ($own.Count -lt 2) { throw 'No encontré los binarios propios en dist\.' }
$toSign = @($own | ForEach-Object FullName)
if ($Unsigned) {
    Write-Host "Sin firmar: $($own.Count) binarios propios (Koma*.exe, Koma*.dll) para SignPath."
    $toSign = @()
}
elseif ($commercial) {
    Write-Host 'Buscando archivos sin firma…'
    $unsigned = @(Get-ChildItem $dist -Recurse -File -Include *.exe, *.dll |
        Where-Object { $toSign -notcontains $_.FullName -and (Get-AuthenticodeSignature $_.FullName).Status -eq 'NotSigned' } |
        ForEach-Object FullName)
    Write-Host "$($unsigned.Count) de terceros sin firma (se firman con el certificado de Koma)."
    $toSign += $unsigned
}
if ($toSign.Count -gt 0) {
    Sign $toSign
    Write-Host "$($toSign.Count) archivos firmados."
}

# ---- 4. Paquete del menú de Windows 11 ----
Step '4/6 Koma-menu.msix (menú de Windows 11)'
$msix = Join-Path $dist 'Koma-menu.msix'
$publisher = if ($Unsigned) { $MsixPublisher } else { $cert.Subject }
if ($UseDist) { Write-Host 'El de dist\ (-UseDist).' }
elseif (-not $publisher) { Write-Host 'Sin -MsixPublisher: no se arma (el instalador no ofrecerá la opción del menú de Windows 11).' -ForegroundColor Yellow }
else {
$stage = Join-Path ([IO.Path]::GetTempPath()) ('koma-sparse-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Force (Join-Path $stage 'Assets') | Out-Null
try {
    $manifest = Get-Content (Join-Path $installer 'sparse\AppxManifest.xml') -Raw -Encoding UTF8
    if ($manifest -notmatch 'Version="0\.0\.0\.0"') { throw 'La plantilla installer\sparse\AppxManifest.xml tiene que llevar Version="0.0.0.0".' }
    if ($manifest -notmatch 'Publisher="CN=Koma"') { throw 'La plantilla installer\sparse\AppxManifest.xml tiene que llevar Publisher="CN=Koma".' }
    $manifest = $manifest -replace 'Version="0\.0\.0\.0"', "Version=""$version.0"""
    # El editor del paquete tiene que ser exactamente el sujeto del certificado con que se firma.
    $manifest = $manifest.Replace('Publisher="CN=Koma"', 'Publisher="' + [Security.SecurityElement]::Escape($publisher) + '"')
    [IO.File]::WriteAllText((Join-Path $stage 'AppxManifest.xml'), $manifest, (New-Object Text.UTF8Encoding($false)))

    # Logos obligatorios del paquete, a su tamaño exacto, desde el símbolo M2 (D-14).
    Add-Type -AssemblyName System.Drawing
    function Save-Logo([string]$source, [string]$target, [int]$size) {
        $img = [Drawing.Image]::FromFile((Join-Path $logoPng $source))
        $bmp = New-Object Drawing.Bitmap $size, $size
        $g = [Drawing.Graphics]::FromImage($bmp)
        try {
            $g.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
            $g.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::HighQuality
            $g.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::HighQuality
            $g.DrawImage($img, 0, 0, $size, $size)
            $bmp.Save((Join-Path $stage "Assets\$target"), [Drawing.Imaging.ImageFormat]::Png)
        }
        finally { $g.Dispose(); $bmp.Dispose(); $img.Dispose() }
    }
    Save-Logo 'koma-48.png' 'Square44x44Logo.png' 44
    Save-Logo 'koma-64.png' 'StoreLogo.png' 50
    Save-Logo 'koma-256.png' 'Square150x150Logo.png' 150

    & $makeappx pack /d $stage /p $msix /nv /o | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'makeappx no pudo armar Koma-menu.msix.' }
    if ($Unsigned) { Write-Host "Koma-menu.msix $version.0 sin firmar (editor: $publisher)." }
    else {
        Sign @($msix)
        Write-Host "Koma-menu.msix $version.0 firmado."
    }
}
finally {
    Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
}
}

# ---- 5. Verificar ----
Step '5/6 Verificando firmas y arranque'
$bad = @()
if ($Unsigned) {
    # Lo propio, firmado por SignPath (-UseDist) o todavía sin firmar; lo de terceros no se toca.
    $signed = @($own | Where-Object { (Get-AuthenticodeSignature $_.FullName).Status -eq 'Valid' })
    Write-Host "  $($signed.Count) de $($own.Count) binarios propios con firma válida."
}
elseif ($commercial) {
    # Todo .exe, .dll y .msix de dist\ con una firma que Windows acepte (la de Koma o la de su autor).
    $all = @(Get-ChildItem $dist -Recurse -File -Include *.exe, *.dll, *.msix)
    foreach ($file in $all) {
        $sig = Get-AuthenticodeSignature $file.FullName
        if ($sig.Status -ne 'Valid') {
            Write-Host ("  {0,-10} {1}  {2}" -f $sig.Status, $file.FullName.Substring($dist.Length + 1), $sig.StatusMessage) -ForegroundColor Red
            $bad += $file.Name
        }
        elseif ($toSign -contains $file.FullName -and -not $sig.TimeStamperCertificate) {
            Write-Host ("  Sin sello de tiempo: {0}" -f $file.Name) -ForegroundColor Red
            $bad += $file.Name
        }
    }
    if ($bad.Count -eq 0) { Write-Host "  $($all.Count) archivos con firma válida ($($toSign.Count + 1) de Koma, con sello de tiempo)." -ForegroundColor Green }
}
else {
    $trusted = Test-Path ("Cert:\LocalMachine\TrustedPeople\$thumb")
    $pending = 0
    foreach ($file in @($own | ForEach-Object FullName) + $msix) {
        $sig = Get-AuthenticodeSignature $file
        $name = Split-Path $file -Leaf
        $ours = $sig.SignerCertificate -and $sig.SignerCertificate.Thumbprint -eq $thumb
        if ($sig.Status -eq 'Valid' -and $ours) {
            Write-Host ("  Valid      {0}" -f $name) -ForegroundColor Green
        }
        elseif (-not $Strict -and -not $trusted -and $ours -and $sig.Status -eq 'UnknownError') {
            # Firma íntegra de CN=Koma; solo falta que Windows confíe en el certificado (lo hace el instalador).
            Write-Host ("  Firmado    {0}  (Valid al confiar en Koma.cer)" -f $name) -ForegroundColor Yellow
            $pending++
        }
        else {
            Write-Host ("  {0,-10} {1}  {2}" -f $sig.Status, $name, $sig.StatusMessage) -ForegroundColor Red
            $bad += $name
        }
    }
    if ($pending -gt 0) {
        Write-Host "  $pending archivos dan «UnknownError» solo porque CN=Koma aún no está en LocalMachine\TrustedPeople de este equipo." -ForegroundColor Yellow
        Write-Host '  El instalador lo agrega (tarea del menú de Windows 11); desde ahí dan «Valid».' -ForegroundColor Yellow
    }
}
if ($bad.Count -gt 0) { throw "Firma incorrecta en: $($bad -join ', ')" }

$selftestDir = Join-Path ([IO.Path]::GetTempPath()) ('koma-selftest-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
$p = Start-Process -FilePath (Join-Path $dist 'Koma.exe') -ArgumentList @('--selftest', '--data-dir', "`"$selftestDir`"") -Wait -PassThru -WindowStyle Hidden
if ($p.ExitCode -ne 0) {
    Get-ChildItem (Join-Path $selftestDir 'Logs') -File -ErrorAction SilentlyContinue | ForEach-Object {
        Write-Host "---- $($_.Name)" -ForegroundColor Yellow
        Get-Content $_.FullName -Encoding UTF8 -Tail 60 | Write-Host
    }
    throw "Koma.exe --selftest terminó con $($p.ExitCode) (registro en $selftestDir\Logs)." }
Write-Host '  --selftest = 0' -ForegroundColor Green
# El selftest arranca libvlc y deja su índice de complementos: sin él, la primera reproducción de cada sesión tarda mucho.
if (-not (Test-Path (Join-Path $dist 'libvlc\win-x64\plugins\plugins.dat'))) { throw 'Falta libvlc\win-x64\plugins\plugins.dat en dist\ (lo crea --selftest).' }
Remove-Item $selftestDir -Recurse -Force -ErrorAction SilentlyContinue

# ---- 6. Instalador ----
if ($NoInstaller) {
    Write-Host "`nListo: $dist (sin instalador)."
    return
}
Step '6/6 Instalador (Inno Setup 6)'
# Inno Setup firma el instalador y el desinstalador con la misma orden ($f: el archivo; $q: comillas).
$signCommand = '$q' + $signtool + '$q ' + (($signArgs | ForEach-Object { if ($_ -match '\s') { '$q' + $_ + '$q' } else { $_ } }) -join ' ') + ' $f'
if ($Unsigned) { $isccArgs = @('/Q', "/DAppVersion=$version") }
else {
    $isccArgs = @('/Q', "/DAppVersion=$version", "/DCertThumbprint=$thumb", '/DSignInstaller=1', "/Skomasign=$signCommand")
    if (-not $commercial) { $isccArgs += '/DSelfSigned=1' }
}
& $iscc @isccArgs (Join-Path $installer 'Koma.iss')
if ($LASTEXITCODE -ne 0) { throw 'Inno Setup no pudo compilar installer\Koma.iss.' }
$setup = Join-Path $installer "Output\Koma-$version-setup.exe"
if (-not (Test-Path $setup)) { throw "No apareció $setup." }
if (-not $Unsigned) {
    $sig = Get-AuthenticodeSignature $setup
    $signedByUs = $sig.SignerCertificate -and $sig.SignerCertificate.Thumbprint -eq $thumb
    if (-not $signedByUs -or ($commercial -and $sig.Status -ne 'Valid')) { throw "El instalador quedó mal firmado ($($sig.Status))." }
}
$size = (Get-Item $setup).Length / 1MB
Write-Host ("`nInstalador: {0} ({1:N1} MB)" -f $setup, $size) -ForegroundColor Green

# ---- 7. Publicar la versión en GitHub ----
if (-not $Release) { return }
# Primero el código, en el repositorio público (Koma-app): la versión publicada siempre tiene su código a la vista.
& (Join-Path $PSScriptRoot 'codigo-publico.ps1') -SkipBuild
Step "7/7 Versión v$version en github.com/$ReleaseRepo"
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$token = $env:GITHUB_TOKEN
if (-not $token) {
    # La que Git ya guardó al subir el código (Administrador de credenciales de Windows).
    # Por un archivo: con «|», Windows PowerShell le antepone una marca BOM y git no reconoce «protocol».
    $query = [IO.Path]::GetTempFileName()
    [IO.File]::WriteAllText($query, "protocol=https`nhost=github.com`n`n")
    $answer = cmd /c "git credential fill < `"$query`" 2>nul"
    Remove-Item $query -Force
    $token = ($answer | Where-Object { $_ -like 'password=*' } | Select-Object -First 1) -replace '^password=', ''
}
if (-not $token) { throw 'No hay una clave de GitHub: sube algo con git una vez (te pedirá iniciar sesión) o define GITHUB_TOKEN.' }
$headers = @{ Authorization = "Bearer $token"; Accept = 'application/vnd.github+json'; 'X-GitHub-Api-Version' = '2022-11-28'; 'User-Agent' = 'Koma-publish' }
$api = "https://api.github.com/repos/$ReleaseRepo"

try { Invoke-RestMethod -Uri $api -Headers $headers | Out-Null }
catch { throw "No encuentro github.com/$ReleaseRepo (o la clave no tiene acceso). Créalo público y con un README." }
$exists = $true
try { Invoke-RestMethod -Uri "$api/releases/tags/v$version" -Headers $headers | Out-Null }
catch { $exists = $false }
if ($exists) { throw "La versión v$version ya está publicada en $ReleaseRepo. Sube el número en Directory.Build.props." }

Write-Host 'Notas:' -ForegroundColor Cyan
Write-Host $notes
$body = @{ tag_name = "v$version"; name = "Koma $version"; body = $notes; draft = $false; prerelease = $false; make_latest = 'true' } | ConvertTo-Json
try {
    $created = Invoke-RestMethod -Method Post -Uri "$api/releases" -Headers $headers -ContentType 'application/json; charset=utf-8' `
        -Body ([Text.Encoding]::UTF8.GetBytes($body))
}
catch { throw "GitHub no creó la versión: $($_.Exception.Message). Si el repositorio está vacío, agrégale un README." }
$assetName = "Koma-$version-setup.exe"
$uploadUrl = "https://uploads.github.com/repos/$ReleaseRepo/releases/$($created.id)/assets?name=$assetName"
Write-Host "Subiendo $assetName…"
$asset = Invoke-RestMethod -Method Post -Uri $uploadUrl -Headers $headers -ContentType 'application/octet-stream' -InFile $setup
Write-Host ("`nPublicada: {0}" -f $created.html_url) -ForegroundColor Green
Write-Host "Las copias de Koma con «Buscar al iniciar» la verán en su próxima búsqueda." -ForegroundColor Green
