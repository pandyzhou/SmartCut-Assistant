# CycloneDX SBOM and third-party notices for the C# release (SmartCutApp.exe / smartcut.exe).
#
# Reads `dotnet list <project> package --include-transitive --format json` output (one file per
# shipped project, after the release build restored them), looks up each package's licence in its
# .nuspec in the NuGet package folder, and writes:
#
#     <Out>/SmartCut-dotnet.cdx.json         CycloneDX 1.5 SBOM
#     <Out>/THIRD_PARTY_NOTICES_DOTNET.txt   package, version, licence (and licence files in full)
#
# Usage (in the release workflow, PowerShell 7):
#     tools/release/dotnet-sbom.ps1 -Version 2.0.0 -Runtime 10.0.1 -Out staging -Lists list-cli.json, list-app.json
#
# The bundled .NET runtime is listed from -Runtime; the OpenCC dictionaries compiled into
# SmartCut.Core carry their own NOTICE/LICENSE. Components the app downloads on the user's machine
# (FFmpeg, ASR and language models, llama.cpp) are not part of the package and are only named.
# Fails, after writing both files, when a package declares no licence.
param(
    [Parameter(Mandatory)] [string] $Version,
    [string] $Runtime = '',
    [Parameter(Mandatory)] [string] $Out,
    [Parameter(Mandatory)] [string[]] $Lists
)
$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$opencc = Join-Path $root 'dotnet/src/SmartCut.Core/OpenCC'
# Packages whose .nuspec declares no licence: id (lower case) -> SPDX expression, checked by hand.
$manualFile = Join-Path $PSScriptRoot 'dotnet_licenses.json'
$downloaded = @(
    'FFmpeg（BtbN 构建，GPL）——首次需要时从上游下载并按固定 SHA-256 校验，不随安装包分发',
    'SenseVoice 语音识别模型（sherpa-onnx 导出）——首次需要时下载并校验',
    'llama.cpp（b12559，MIT）——用户在“本地模型档位”里选择下载',
    'Qwen3 GGUF 本地模型（Apache-2.0）——用户在“本地模型档位”里选择下载'
)
$utf8 = [System.Text.UTF8Encoding]::new($false)

function Read-Text([string] $path) {
    # UTF-8 with or without a BOM, bad bytes replaced; line ends as "`n".
    ([System.IO.File]::ReadAllText($path, [System.Text.Encoding]::UTF8) -replace "`r`n", "`n" -replace "`r", "`n").Trim()
}

# Every top-level and transitive package of the given projects, once per (id, version).
$found = @{}
foreach ($list in $Lists) {
    $doc = Read-Text $list | ConvertFrom-Json
    foreach ($project in @($doc.projects)) {
        foreach ($framework in @($project.frameworks)) {
            foreach ($key in 'topLevelPackages', 'transitivePackages') {
                foreach ($item in @($framework.$key)) {
                    if ($null -eq $item) { continue }
                    $packageVersion = if ($item.resolvedVersion) { $item.resolvedVersion } else { $item.requestedVersion }
                    if ($item.id -and $packageVersion) {
                        $sortKey = $item.id.ToLowerInvariant() + "`0" + $packageVersion
                        if (-not $found.ContainsKey($sortKey)) {
                            $found[$sortKey] = [pscustomobject]@{ Name = [string] $item.id; Version = [string] $packageVersion }
                        }
                    }
                }
            }
        }
    }
}
$sortKeys = [string[]] @($found.Keys)
[Array]::Sort($sortKeys, [System.StringComparer]::Ordinal)

$manual = @{}
if (Test-Path $manualFile) {
    foreach ($property in (Read-Text $manualFile | ConvertFrom-Json).PSObject.Properties) {
        if (-not $property.Name.StartsWith('_')) { $manual[$property.Name.ToLowerInvariant()] = [string] $property.Value }
    }
}

$nuget = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $HOME '.nuget/packages' }

# Licence expression or file text, project URL, authors and copyright from the .nuspec.
function Get-NuspecInfo([string] $name, [string] $packageVersion) {
    $info = @{ license = $null; license_text = $null; url = $null; authors = $null; copyright = $null }
    $folder = Join-Path $nuget (Join-Path $name.ToLowerInvariant() $packageVersion.ToLowerInvariant())
    $path = Join-Path $folder ($name.ToLowerInvariant() + '.nuspec')
    if (-not (Test-Path $path -PathType Leaf)) { return $info }
    $xml = [System.Xml.XmlDocument]::new()
    $xml.Load($path)
    $meta = $xml.DocumentElement.ChildNodes | Where-Object { $_.LocalName -eq 'metadata' } | Select-Object -First 1
    if ($null -eq $meta) { return $info }
    $values = @{}
    foreach ($child in $meta.ChildNodes) {
        if ($child.NodeType -eq [System.Xml.XmlNodeType]::Element) { $values[$child.LocalName] = $child }
    }
    $licence = $values['license']
    if ($null -ne $licence -and $licence.InnerText.Trim()) {
        if ($licence.GetAttribute('type') -eq 'file') {
            $info.license = 'file:' + $licence.InnerText.Trim()
            $textPath = Join-Path $folder $licence.InnerText.Trim()
            if (Test-Path $textPath -PathType Leaf) { $info.license_text = Read-Text $textPath }
        } else {
            $info.license = $licence.InnerText.Trim()
        }
    } elseif ($null -ne $values['licenseUrl']) {
        $info.license = 'url:' + $values['licenseUrl'].InnerText.Trim()
    }
    foreach ($pair in @(@('url', 'projectUrl'), @('authors', 'authors'), @('copyright', 'copyright'))) {
        $node = $values[$pair[1]]
        if ($null -ne $node -and $node.InnerText.Trim()) { $info[$pair[0]] = $node.InnerText.Trim() }
    }
    return $info
}

$rows = foreach ($sortKey in $sortKeys) {
    $package = $found[$sortKey]
    $info = Get-NuspecInfo $package.Name $package.Version
    if (-not $info.license -and $manual.ContainsKey($package.Name.ToLowerInvariant())) {
        $info.license = $manual[$package.Name.ToLowerInvariant()]
    }
    [pscustomobject]@{ Name = $package.Name; Version = $package.Version; Info = $info }
}
$rows = @($rows)

$components = [System.Collections.Generic.List[object]]::new()
$missing = [System.Collections.Generic.List[string]]::new()
foreach ($row in $rows) {
    $purl = "pkg:nuget/$($row.Name)@$($row.Version)"
    $component = [ordered]@{ type = 'library'; 'bom-ref' = $purl; name = $row.Name; version = $row.Version; purl = $purl }
    $value = $row.Info.license
    if (-not $value) {
        $missing.Add($row.Name)
    } elseif ($value.StartsWith('file:')) {
        $component.licenses = @([ordered]@{ license = [ordered]@{ name = '见随附许可文件 ' + $value.Substring(5) } })
    } elseif ($value.StartsWith('url:')) {
        $component.licenses = @([ordered]@{ license = [ordered]@{ name = '见许可链接'; url = $value.Substring(4) } })
    } else {
        $component.licenses = @([ordered]@{ expression = $value })
    }
    if ($row.Info.url) {
        $component.externalReferences = @([ordered]@{ type = 'website'; url = $row.Info.url })
    }
    $components.Add($component)
}
if ($Runtime) {
    $purl = "pkg:nuget/Microsoft.NETCore.App.Runtime.win-x64@$Runtime"
    $components.Add([ordered]@{
        type = 'framework'; 'bom-ref' = $purl; name = 'Microsoft.NETCore.App.Runtime.win-x64'; version = $Runtime
        purl = $purl; licenses = @([ordered]@{ expression = 'MIT' })
    })
}
$components.Add([ordered]@{
    type = 'data'; 'bom-ref' = 'opencc-dictionaries'; name = 'OpenCC dictionaries'
    licenses = @([ordered]@{ expression = 'Apache-2.0' })
    externalReferences = @([ordered]@{ type = 'website'; url = 'https://github.com/BYVoid/OpenCC' })
})
$sbom = [ordered]@{
    bomFormat = 'CycloneDX'; specVersion = '1.5'
    serialNumber = "urn:uuid:$([guid]::NewGuid())"; version = 1
    metadata = [ordered]@{
        timestamp = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ', [System.Globalization.CultureInfo]::InvariantCulture)
        component = [ordered]@{
            type = 'application'; 'bom-ref' = 'smartcut'; name = 'SmartCut 智能剪辑助手（C# 版）'
            version = $Version; licenses = @([ordered]@{ expression = 'MIT' })
        }
    }
    components = $components.ToArray()
}

$lines = [System.Collections.Generic.List[string]]::new()
$lines.Add("SmartCut 智能剪辑助手（C# 版）$Version 第三方组件说明")
$lines.Add('')
$lines.Add('本软件以 MIT 许可发布（见 LICENSE）。安装包里还包含下列第三方组件，各自按其许可分发。')
$lines.Add('')
foreach ($row in $rows) {
    $lines.Add("$($row.Name) $($row.Version)")
    $lines.Add('  许可：' + $(if ($row.Info.license) { $row.Info.license } else { '未在包里声明' }))
    foreach ($pair in @(@('项目', 'url'), @('作者', 'authors'), @('版权', 'copyright'))) {
        if ($row.Info[$pair[1]]) { $lines.Add("  $($pair[0])：$($row.Info[$pair[1]])") }
    }
    if ($row.Info.license_text) {
        $lines.Add('')
        $lines.Add($row.Info.license_text)
        $lines.Add('')
    }
    $lines.Add('')
}
if ($Runtime) {
    $lines.Add("Microsoft .NET Runtime $Runtime（随程序自包含发布）")
    $lines.Add('  许可：MIT')
    $lines.Add('  项目：https://github.com/dotnet/runtime')
    $lines.Add('')
}
$lines.Add('OpenCC 简繁转换词典（编进 SmartCut.Core）')
$lines.Add('  许可：Apache-2.0')
$lines.Add('')
foreach ($fileName in 'NOTICE.txt', 'LICENSE.txt') {
    $path = Join-Path $opencc $fileName
    if (Test-Path $path -PathType Leaf) {
        $lines.Add((Read-Text $path))
        $lines.Add('')
    }
}
$lines.Add('不随安装包分发、在用户机器上按需下载的组件：')
foreach ($item in $downloaded) { $lines.Add('  · ' + $item) }
$lines.Add('')

New-Item -ItemType Directory -Force -Path $Out | Out-Null
$outDir = (Resolve-Path $Out).Path
$json = ($sbom | ConvertTo-Json -Depth 20) -replace "`r`n", "`n"
[System.IO.File]::WriteAllText((Join-Path $outDir 'SmartCut-dotnet.cdx.json'), $json + "`n", $utf8)
# The notices are read in Notepad: UTF-8 with a BOM and CRLF line ends.
$notices = (($lines -join "`n") + "`n") -replace "`n", "`r`n"
[System.IO.File]::WriteAllText((Join-Path $outDir 'THIRD_PARTY_NOTICES_DOTNET.txt'), $notices, [System.Text.UTF8Encoding]::new($true))
Write-Host "SBOM：$($components.Count) 个组件"
if ($missing.Count -gt 0) {
    throw "这些包没有声明许可，发布前要人工确认后写进 tools/release/dotnet_licenses.json：$($missing -join ', ')"
}
