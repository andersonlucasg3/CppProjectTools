# CppProjectTools

Ferramentas de build dos projetos da engine, sem CMake: cada projeto declara as suas
definições em `*.Project.cs` / `*.Module.cs` e o ProjectTools compila, liga e empacota a
partir dessas definições.

## Comandos

| Comando | Args principais | O que faz |
|---|---|---|
| `Compile` | `Project`, `Platform`, `Configuration`, `Arch`, `Modules`, `Recompile` | compila e liga os módulos do projeto (e das dependências de projeto) |
| `Clean` | `Project`, `Platform`, `Configuration`, `Modules` | limpa objetos/binários do projeto |
| `GenerateProject` | `Project`, `Platform` | gera o projeto Visual Studio |
| `Package` | `Project`, `Platform`, `Configuration`, `Arch` (opcional), `Publish` (opcional), `Recompile` (opcional) | compila e distribui o projeto empacotado |

Os scripts em `Scripts/` são forwarders finos: publicam o ProjectTools em
`./Binaries/DotNet/ProjectTools` e chamam o comando com os argumentos montados. A chamada é
feita com `dotnet ./Binaries/DotNet/ProjectTools/ProjectTools.dll` (o apphost nativo
`ProjectTools.exe` só é usado quando `dotnet` não está no PATH), o que evita a falha do
apphost dentro de workspaces restritos, onde o `dotnet publish` interno do ProjectFinder
quebra com `MSB1025`/`UnauthorizedAccessException` ao criar o temp do MSBuild. Exemplo:

```powershell
pwsh Scripts/Compile.ps1 -Project Game -Platform Windows -Configuration Release -Recompile
pwsh Scripts/Package.ps1 -Project SocietySimulator -Platform Windows -Configuration Release
pwsh Scripts/Package.ps1 -Project SocietySimulator -Platform Windows -Configuration Release -Publish C:\Users\me\Downloads\pub
```

## Empacotamento agnóstico (`Package`)

O comando `Package` não conhece nenhum projeto, produto, DLL ou caminho específico: tudo vem
das definições carregadas de `*.Project.cs` / `*.Module.cs` do diretório atual.

### Entrada: `PackageDefinition`

Um projeto adere ao empacotamento sobrescrevendo `AProjectDefinition.Package`:

```csharp
public class MyProject : AProjectDefinition
{
    public override string Name => "MyProject";

    public override PackageDefinition? Package { get; } = new()
    {
        ProductName = "MyProduct",                       // nome distribuível
        MainModule = "MyApp",                            // módulo Application que vira o exe
        ExecutableName = "MyProduct.exe",                // renome opcional (default: nome do link)
        Aliases = ["MyProduct"],                         // nomes extras aceitos por -Project
        ExtraFiles = ["../Packaging/README.txt"],        // relativo à raiz do projeto; vai pelo nome
        ExtraDirectories = [],                           // relativo à raiz do projeto; vai inteira
        RuntimeDirectories = ["VulkanShaders"],          // relativo a Binaries/<Plat>/<Config>
        Zip = true,                                      // default true
        Version = null,                                  // default: git describe --tags --always --dirty
    };
}
```

Regras de montagem (nenhuma lista manual de DLLs):

1. **Executável** — binário ligado do `MainModule` (precisa ser `EModuleBinaryType.Application`),
   copiado para `<ProductName>/` com o `ExecutableName` quando declarado.
2. **Bibliotecas** — fecho transitivo de dependências do `MainModule` (dependências `Any` +
   dependências da plataforma alvo) filtrado para `EModuleBinaryType.DynamicLibrary`; o nome
   de cada arquivo vem do toolchain (`LinkAction`), nunca do projeto.
3. **Recursos** — cada diretório de `CopyResourcesDirectories` de cada módulo do fecho já é
   copiado pelo build para `Binaries/<Plat>/<Config>/<nome>`; o pacote copia essa pasta
   inteira. Diretórios gerados no build por outros meios (ex.: os shaders SPIR-V compilados
   por uma additional compile action) são declarados em `RuntimeDirectories`.
4. **Extras** — `ExtraFiles`/`ExtraDirectories` vêm da raiz do projeto e entram como estão
   (README, licenças, ...).
5. **Sanidade de dependências** — o comando exige que o exe e todas as DLLs do fecho
   declarado existam no pacote antes de gerar o manifest. Ele **não** percorre imports PE:
   o contrato é o fecho de módulos declarado nas definições (ver "Limites").

### Resolução de `-Project`

`-Project` aceita, nesta ordem: o nome do projeto (`Game`), o `ProductName` do pacote
(`SocietySimulator`) ou um dos `Aliases`. A resolução é feita em `ProjectFinder` a partir das
definições carregadas; o nome resolvido é o usado no `Compile`.

### Saídas

Tudo é gerado a partir do diretório atual (o `Compile` também usa o cwd como raiz):

```
dist/
  <ProductName>/                          árvore do pacote (exe, DLLs, recursos, extras, manifest.json)
  <ProductName>-<version>.zip             a mesma árvore com raiz <ProductName>/ (se Zip = true)
```

`-Publish=<destino>` copia `dist/<ProductName>/` e o zip para `<destino>/<ProductName>/` e
`<destino>/<ProductName>-<version>.zip`, criando o destino se necessário. O `dist/` local
continua sendo gerado (o publish é entrega, não redirecionamento).

`manifest.json` (JSON indentado, ordem estável por `path` ordinal):

```json
{
  "product": "MyProduct",
  "version": "<git describe --tags --always --dirty>",
  "commit": "<git rev-parse HEAD do repositório do projeto>",
  "platform": "Windows",
  "configuration": "Release",
  "created_utc": "2026-12-01T00:00:00Z",
  "total_files": 3,
  "total_size": 123,
  "files": [
    { "path": "MyProduct.exe", "size": 123, "sha256": "..." }
  ]
}
```

`total_files`/`total_size` contam apenas os arquivos descritos (todos menos o próprio
`manifest.json`), com caminhos separados por `/`.

### Limites

- Sem grafo de imports PE: o conjunto de DLLs é o fecho de módulos declarado. Um módulo que
  carregue uma DLL fora desse fecho precisa declará-la como dependência (ou entrar em
  `ExtraFiles`), senão ela não é empacotada.
- Recursos são copiados como o build os deixou; diretórios de runtime gerados fora de
  `CopyResourcesFolders` precisam de `RuntimeDirectories` no projeto.
- O pacote é um diretório + zip simples: sem instalador, assinatura, MSI/MSIX ou app bundle
  (o app bundle macOS continua em `PackageAppBundleCompileAction`).
- Um projeto sem `PackageDefinition` não pode ser empacotado (mensagem clara, exit != 0).
