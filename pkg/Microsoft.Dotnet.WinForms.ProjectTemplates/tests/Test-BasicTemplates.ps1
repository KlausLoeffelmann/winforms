#Requires -Version 7.0
param(
    [Parameter(Mandatory = $true)]
    [string] $TemplatePackage,
    [string] $DotNet,
    [string] $OutputRoot,
    [string] $ResultPath
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repository = [IO.Path]::GetFullPath([IO.Path]::Combine($PSScriptRoot, '..\..\..'))
if (-not $DotNet) {
    $DotNet = Join-Path $repository '.dotnet\dotnet.exe'
}
if (-not $OutputRoot) {
    $OutputRoot = Join-Path $repository 'artifacts\tmp\BasicTemplateTests'
}
$TemplatePackage = (Resolve-Path -LiteralPath $TemplatePackage).Path
$output = [IO.Directory]::CreateDirectory((Join-Path $OutputRoot ([Guid]::NewGuid().ToString('N')))).FullName
$hiveArguments = @('--debug:custom-hive', (Join-Path $output 'hive'))

function Invoke-DotNet {
    param([string[]] $Arguments)
    & $DotNet @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet $($Arguments -join ' ') failed with exit code $LASTEXITCODE."
    }
}

function Assert-Condition {
    param([bool] $Condition, [string] $Message)
    if (-not $Condition) {
        throw $Message
    }
}

# Verify the packed artifact, including preservation of all existing template payloads.
$archive = [IO.Compression.ZipFile]::OpenRead($TemplatePackage)
try {
    $nuspec = @($archive.Entries | Where-Object FullName -Like '*.nuspec')
    Assert-Condition ($nuspec.Count -eq 1) 'Expected one package manifest.'
    $reader = [IO.StreamReader]::new($nuspec[0].Open())
    try {
        [xml] $manifest = $reader.ReadToEnd()
    }
    finally {
        $reader.Dispose()
    }
    Assert-Condition ($manifest.SelectNodes("//*[local-name()='packageType' and @name='Template']").Count -eq 1) `
        'The package must advertise the Template package type.'
    Assert-Condition (@($archive.Entries | Where-Object FullName -Like 'lib/*').Count -eq 0) `
        'A template package must not contain compiled library output.'
    Assert-Condition (@($archive.Entries | Where-Object {
        $_.FullName -match '(^|/)(scaffolds|WinFormsApplicationBuilder-Hybrid-(CSharp|VisualBasic))(/|$)|(^|/)template\.pending\.json$'
    }).Count -eq 0) 'The gated Hybrid scaffolds must not be included in the template package.'

    $content = Join-Path $PSScriptRoot '..\content'
    $classicFolders = @(Get-ChildItem $content -Directory | Where-Object Name -NotLike 'WinFormsApplicationBuilder-*')
    foreach ($folder in $classicFolders) {
        foreach ($file in Get-ChildItem $folder.FullName -Recurse -File) {
            $relative = $folder.Name + '/' + [IO.Path]::GetRelativePath($folder.FullName, $file.FullName).Replace('\', '/')
            $entries = @($archive.Entries | Where-Object { $_.FullName.EndsWith($relative, [StringComparison]::Ordinal) })
            Assert-Condition ($entries.Count -eq 1) "Missing or duplicate classic payload: $relative"
            $stream = $entries[0].Open()
            $hash = [Security.Cryptography.SHA256]::Create()
            try {
                $packedHash = [BitConverter]::ToString($hash.ComputeHash($stream)).Replace('-', '')
            }
            finally {
                $hash.Dispose()
                $stream.Dispose()
            }
            Assert-Condition ($packedHash -eq (Get-FileHash $file.FullName -Algorithm SHA256).Hash) `
                "Classic payload changed during packaging: $relative"
        }
    }
}
finally {
    $archive.Dispose()
}

$installed = $false
$generatedProjects = [Collections.Generic.List[string]]::new()
try {
    Invoke-DotNet -Arguments (@('new', 'install', $TemplatePackage) + $hiveArguments)
    $installed = $true
    $catalog = & $DotNet new list @hiveArguments 2>&1
    Assert-Condition ($LASTEXITCODE -eq 0) "Template discovery failed: $catalog"
    Assert-Condition (($catalog -join "`n") -notmatch 'winforms-builder-hybrid') `
        'The gated Hybrid scaffold must not be discoverable.'
    $initialCatalog = $catalog -join "`n"
    foreach ($language in @('CSharp', 'VisualBasic')) {
        $scaffold = Join-Path $PSScriptRoot "..\scaffolds\WinFormsApplicationBuilder-Hybrid-$language"
        Invoke-DotNet -Arguments (@('new', 'install', $scaffold) + $hiveArguments)
        $catalog = & $DotNet new list @hiveArguments 2>&1
        Assert-Condition ($LASTEXITCODE -eq 0) "Template discovery failed after scanning the $language scaffold: $catalog"
        Assert-Condition (($catalog -join "`n") -ceq $initialCatalog) `
            "Scanning the $language scaffold must not change the installed template catalog."
    }
    Write-Output 'PASS Hybrid scaffold package exclusion and discovery gates'
    $identities = [Collections.Generic.HashSet[string]]::new()
    foreach ($case in @(
        @{ Language = 'C#'; Extension = 'cs'; Name = 'BasicCSharp' },
        @{ Language = 'VB'; Extension = 'vb'; Name = 'BasicVisualBasic' },
        @{ Language = 'C#'; Extension = 'cs'; Name = 'CSharp App.1' },
        @{ Language = 'VB'; Extension = 'vb'; Name = 'VB App.1' }
    )) {
        $destination = Join-Path $output $case.Name
        Invoke-DotNet -Arguments (@('new', 'winforms-builder', '--language', $case.Language,
            '--name', $case.Name, '--output', $destination, '--no-restore', '--no-update-check') + $hiveArguments)
        $extension = $case.Extension
        $expected = @("$($case.Name).${extension}proj", "Program.$extension", "Form1.$extension",
            "Form1.Designer.$extension", "StartupPreferences.$extension", 'README.md')
        $actual = @(Get-ChildItem $destination -Recurse -File | ForEach-Object {
            [IO.Path]::GetRelativePath($destination, $_.FullName)
        })
        Assert-Condition (@(Compare-Object $expected $actual).Count -eq 0) `
            "Unexpected generated files for $($case.Name): $($actual -join ', ')"
        [xml] $project = Get-Content (Join-Path $destination "$($case.Name).${extension}proj") -Raw
        Assert-Condition ($project.SelectSingleNode('/Project/PropertyGroup/TargetFramework').InnerText -eq 'net12.0-windows') `
            'The builder template must not imply support for older frameworks.'
        Assert-Condition ($project.SelectNodes('//ProjectReference | //Import[@Project]').Count -eq 0) `
            'Generated projects must not embed repository references or build imports.'
        $hosting = $project.SelectSingleNode("//PackageReference[@Include='Microsoft.Extensions.WinForms.Hosting']")
        Assert-Condition ($hosting.Version -eq '12.0.0-dev') 'Expected the explicitly pinned prototype hosting version.'
        $program = Get-Content (Join-Path $destination "Program.$extension") -Raw
        Assert-Condition ($program -match 'AddWinFormsUserSettingsService' -and
            $program -match 'AddWinFormsExceptionService' -and
            $program -match 'UseWinFormsLogging' -and
            $program -match 'UseStartupForm') 'Missing the basic startup sample APIs.'
        Assert-Condition ($program -notmatch 'UseApplicationContext|AddOptions|ConfigureWinFormsConfiguration') `
            'The minimal template must not add options or configuration examples.'
        $identity = [regex]::Match($program, 'WinFormsApp\.[0-9a-fA-F-]{36}').Value
        Assert-Condition ($identity.Length -gt 0 -and $identities.Add($identity)) `
            'Each generated application must have a distinct, stable settings-ID literal.'
        if ($case.Language -eq 'VB') {
            Assert-Condition ($project.SelectSingleNode('/Project/PropertyGroup/StartupObject').InnerText -eq 'Sub Main') `
                'VB must use explicit Main startup, independently of the host.'
        }
        foreach ($file in Get-ChildItem $destination -Recurse -File) {
            Assert-Condition (-not ([IO.File]::ReadAllText($file.FullName).Contains('Company.WinFormsBuilderApp1'))) `
                "Unexpanded source-name token in $($file.Name)."
        }
        Write-Output "PASS creation and manifest: $($case.Language), $($case.Name)"
        $generatedProjects.Add((Join-Path $destination "$($case.Name).${extension}proj"))
    }

    $rejected = & $DotNet new winforms-builder --framework net10.0 --no-restore `
        --output (Join-Path $output 'unsupported') @hiveArguments 2>&1
    Assert-Condition ($LASTEXITCODE -ne 0) "Unsupported framework unexpectedly accepted: $rejected"
    Write-Output 'PASS unsupported framework rejection'

    $snapshots = @{}
    foreach ($projectPath in $generatedProjects) {
        foreach ($file in Get-ChildItem (Split-Path $projectPath) -Recurse -File) {
            $snapshots[$file.FullName] = (Get-FileHash $file.FullName -Algorithm SHA256).Hash
        }
    }
    Invoke-DotNet -Arguments (@('new', 'update', '--check-only') + $hiveArguments)
    Invoke-DotNet -Arguments (@('new', 'uninstall', 'Microsoft.Dotnet.WinForms.ProjectTemplates') + $hiveArguments)
    $installed = $false
    Invoke-DotNet -Arguments (@('new', 'install', $TemplatePackage) + $hiveArguments)
    $installed = $true
    $replacementCatalog = & $DotNet new list @hiveArguments 2>&1
    Assert-Condition ($LASTEXITCODE -eq 0 -and ($replacementCatalog -join "`n") -ceq $initialCatalog) `
        'Replacing the same package must preserve the template catalog.'
    Invoke-DotNet -Arguments (@('new', 'winforms-builder', '--language', 'C#',
        '--name', 'ReinstalledCSharp', '--output', (Join-Path $output 'ReinstalledCSharp'),
        '--no-restore', '--no-update-check') + $hiveArguments)
    foreach ($file in $snapshots.Keys) {
        Assert-Condition ((Get-FileHash $file -Algorithm SHA256).Hash -eq $snapshots[$file]) `
            "Package replacement modified an existing generated file: $file"
    }
    Write-Output 'PASS update check and same-version replacement preserve existing applications'
}
finally {
    if ($installed) {
        Invoke-DotNet -Arguments (@('new', 'uninstall', 'Microsoft.Dotnet.WinForms.ProjectTemplates') + $hiveArguments)
        $remaining = & $DotNet new list @hiveArguments 2>&1
        Assert-Condition ($LASTEXITCODE -eq 0 -and ($remaining -join "`n") -notmatch '\bwinforms-builder\b') `
            "Uninstall left the builder template discoverable: $remaining"
    }
}
if ($ResultPath) {
    @{ Output = $output; Projects = $generatedProjects.ToArray() } |
        ConvertTo-Json -Depth 3 | Set-Content -LiteralPath $ResultPath -Encoding utf8
}
Write-Output "PASS basic-template checks. Generated projects retained at $output"
