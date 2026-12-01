#!/usr/local/bin/pwsh

using namespace System.Collections.Generic

param(
    [string] $Project,

    [ValidateSet(
        "iOS",
        "tvOS",
        "visionOS",
        "macOS",
        "Windows",
        "Android"
    )]
    [string] $Platform,

    [ValidateSet(
        "Debug",
        "Release"
    )]
    [string] $Configuration = "Release",

    [ValidateSet(
        "Any",
        "x64",
        "Arm64"
    )]
    [string] $Architecture = "x64",

    [string] $Publish,

    [switch] $Recompile,
    [switch] $SkipCompileProjectTools
)

$CommonsScript = "$PSScriptRoot/Commons.ps1"

. $CommonsScript

if (-not $SkipCompileProjectTools)
{
    CompileProjectTools

    if (-not $?)
    {
        return
    }
}

$Arguments = [List[string]]::new()

$Arguments.Add("Package")

AddArgument ([ref]$Arguments) "Project" $Project
AddArgument ([ref]$Arguments) "Platform" $Platform
AddArgument ([ref]$Arguments) "Configuration" $Configuration
AddArgument ([ref]$Arguments) "Arch" $Architecture
AddArgument ([ref]$Arguments) "Publish" $Publish
AddSwitch ([ref]$Arguments) "Recompile" $Recompile

Write-Host "Location: $(Get-Location)"

& "$(Get-Location)/Binaries/DotNet/ProjectTools/ProjectTools" $Arguments

Exit $LASTEXITCODE
