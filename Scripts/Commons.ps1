using namespace System.Collections.Generic

[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

function AddArgument()
{
    param (
        [ref][string[]] $Arguments,
        [string] $ParameterName,
        [string] $Value
    )

    if ([string]::IsNullOrEmpty($Value))
    {
        return
    }
    
    $Arguments.Value.Add("-$ParameterName=$Value")
}

function AddSwitch()
{
    param(
        [ref][string[]] $Arguments,
        [string] $ParameterName,
        [bool] $Add
    )

    if (-not $Add) 
    {
        return
    }

    $Arguments.Value.Add("-$ParameterName")
}

function CompileProjectTools
{
    Write-Host "Compiling bundled ProjectTools"

    $ProjectToolsProject = "$PSScriptRoot/../ProjectTools.csproj"
    $ProjectToolsOutput = "$(Get-Location)/Binaries/DotNet/ProjectTools"

    $Output = dotnet publish $ProjectToolsProject -c Debug -o $ProjectToolsOutput

    if (!$?)
    {
        Write-Host "ProjectTools compilation failed:`n$Output" -ForegroundColor Red
    }
    else
    {
        Write-Host "ProjectTools compiled successfully." -ForegroundColor Green
    }
}

# Invoca o ProjectTools já publicado em Binaries/DotNet/ProjectTools.
# O padrão é `dotnet <ProjectTools.dll>`: o apphost nativo `ProjectTools.exe` é evitado
# porque, em alguns workspaces (ex.: sandbox do DSH no Windows), o `dotnet publish` que o
# ProjectFinder dispara a partir dele falha com MSB1025/UnauthorizedAccessException ao
# criar o diretório temporário do MSBuild. O dll roda no mesmo runtime, com o mesmo cwd e
# os mesmos argumentos. Sem `dotnet` no PATH, cai para o apphost; isso não torna o comando
# funcional, porque o próprio ProjectTools executa `dotnet publish` das definições em todo
# comando (ProjectFinder) - o fallback só preserva o caminho antigo e o erro do apphost.
function InvokeProjectTools()
{
    param(
        [Parameter(Mandatory = $true)]
        [string[]] $Arguments
    )

    $ProjectToolsDirectory = "$(Get-Location)/Binaries/DotNet/ProjectTools"
    $ProjectToolsDll = "$ProjectToolsDirectory/ProjectTools.dll"

    if (Get-Command dotnet -ErrorAction SilentlyContinue)
    {
        & dotnet $ProjectToolsDll $Arguments
    }
    else
    {
        & "$ProjectToolsDirectory/ProjectTools" $Arguments
    }
}