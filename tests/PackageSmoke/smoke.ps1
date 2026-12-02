$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$run = Join-Path $repo "artifacts/package-smoke/$([Guid]::NewGuid().ToString('N'))"
$feed = Join-Path $run 'feed'
$consumer = Join-Path $run 'consumer with spaces'
$cache = Join-Path $run 'packages'
$version = ([xml](Get-Content (Join-Path $repo 'Directory.Build.props') -Raw)).Project.PropertyGroup.Version

function Invoke-Dotnet {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet $args failed with exit code $LASTEXITCODE" }
}

New-Item -ItemType Directory -Path $feed, $consumer | Out-Null
Invoke-Dotnet pack (Join-Path $repo 'ControlBatyr.slnx') -c Release -o $feed
$packages = @(Get-ChildItem $feed -Filter '*.nupkg')
if ($packages.Count -ne 5) { throw "Expected five packages, found $($packages.Count)." }
foreach ($id in 'ControlBatyr', 'ControlBatyr.Connections', 'ControlBatyr.Requirements', 'ControlBatyr.Inspection', 'ControlBatyr.Rules') {
    $package = Join-Path $feed "$id.$version.nupkg"
    if (!(Test-Path $package)) { throw "Missing $id $version" }
    $archive = [IO.Compression.ZipFile]::OpenRead($package)
    try {
        $reader = [IO.StreamReader]::new($archive.GetEntry("$id.nuspec").Open())
        try { $metadata = ([xml]$reader.ReadToEnd()).package.metadata } finally { $reader.Dispose() }
        if ($metadata.id -ne $id -or $metadata.version -ne $version -or
            !$metadata.description -or $metadata.license.type -ne 'expression' -or
            $metadata.license.InnerText -ne 'MIT' -or !$metadata.repository.url -or
            $metadata.readme -ne 'README.md' -or !$archive.GetEntry('README.md')) {
            throw "Missing or incorrect package metadata in $id."
        }
        if ($id -eq 'ControlBatyr' -and @($metadata.dependencies.group.dependency | Where-Object { $_ }).Count -ne 0) {
            throw 'The attribute package must have no package dependencies.'
        }
        if ($id -eq 'ControlBatyr.Inspection' -and
            ($metadata.developmentDependency -ne 'true' -or
             $metadata.frameworkReferences -or
             !$archive.GetEntry('build/ControlBatyr.Inspection.props') -or
             !$archive.GetEntry('build/ControlBatyr.Inspection.targets') -or
             !$archive.GetEntry('tools/net10.0/any/ControlBatyr.Inspection.dll') -or
             !$archive.GetEntry('tools/net10.0/any/ControlBatyr.Inspection.runtimeconfig.json') -or
             @($archive.Entries | Where-Object FullName -Like 'lib/*').Count -ne 0)) {
            throw 'Inspection must contain build integration and a tool, with no runtime library.'
        }
        if ($id -eq 'ControlBatyr.Rules' -and
            (!$archive.GetEntry('build/ControlBatyr.Rules.targets') -or
             !$archive.GetEntry('tools/net10.0/any/ControlBatyr.Rules.dll') -or
             @($archive.Entries | Where-Object FullName -Like 'lib/*').Count -ne 0)) {
            throw 'Rules must contain build integration and validation, with no runtime library.'
        }
    } finally { $archive.Dispose() }
}

Copy-Item (Join-Path $PSScriptRoot 'Consumer.csproj'), (Join-Path $PSScriptRoot 'Consumer.cs'), (Join-Path $PSScriptRoot 'LibraryRequirements.cs') $consumer
Copy-Item (Join-Path $PSScriptRoot 'ProjectDependency'), (Join-Path $PSScriptRoot 'Runner') $consumer -Recurse
# Isolate the consumer from repository build defaults and configured package sources.
Set-Content (Join-Path $consumer 'Directory.Build.props') '<Project />'
Set-Content (Join-Path $consumer 'Directory.Build.targets') '<Project />'
$escapedFeed = [System.Security.SecurityElement]::Escape($feed)
Set-Content (Join-Path $consumer 'NuGet.Config') @"
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="$escapedFeed" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <clear />
    <packageSource key="local"><package pattern="ControlBatyr*" /></packageSource>
    <packageSource key="nuget.org"><package pattern="Microsoft.*" /><package pattern="Markdig" /></packageSource>
  </packageSourceMapping>
</configuration>
"@
$project = Join-Path $consumer 'Consumer.csproj'
Invoke-Dotnet restore $project --configfile (Join-Path $consumer 'NuGet.Config') --packages $cache "-p:ControlBatyrPackageVersion=$version"
Invoke-Dotnet build $project --no-restore "-p:ControlBatyrPackageVersion=$version"
$document = Join-Path $consumer 'docs/business-api/ticket.md'
if (!(Test-Path (Join-Path $consumer 'docs/business-api/index.md')) -or !(Test-Path $document)) {
    throw 'The package build did not generate business API documents.'
}
$modelFile = Join-Path $consumer 'docs/business-api/business-api.json'
if (!(Test-Path $modelFile) -or
    !(Get-Content (Join-Path $consumer 'docs/business-api/.controlbatyr-generated')).Contains('business-api.json')) {
    throw 'The model must be generated and owned by the manifest.'
}
$model = Get-Content $modelFile -Raw | ConvertFrom-Json
if ($model.Domains[0].Operations[0].Node.Id -ne 'A:Consumer|M:PackageSmoke.TicketManager.Issue(System.Int32)') {
    throw 'The model must expose the compiled operation identifier.'
}
if ($model.Domains[0].Node.Id -ne 'A:Consumer|T:PackageSmoke.TicketManager') {
    throw 'The internal manager must appear in the model.'
}
$markdown = Get-Content $document -Raw
$reference = Join-Path $consumer 'docs/business-api/ticket.reference.md'
if (!(Test-Path $reference) -or !$markdown.Contains('[Issue](ticket.reference.md#') -or
    $markdown.Contains('**Parameters**') -or $markdown.Contains('**Returns:')) {
    throw 'The overview must link to a separate reference without contract details.'
}
$markdown = Get-Content $reference -Raw
foreach ($text in 'Issues a ticket with the requested identifier.', 'TicketManager', 'Issue', 'Issued ticket keeps its identifier', '[Source]') {
    if (!$markdown.Contains($text)) { throw "Generated document is missing: $text" }
}
$output = Join-Path $consumer 'bin/Debug/net10.0'
if (Test-Path (Join-Path $output 'Markdig.dll')) {
    throw 'The core must exercise a NuGet dependency that is not copy-local.'
}
$references = Get-Content (Join-Path $consumer 'obj/Debug/net10.0/controlbatyr-references.txt')
if (!($references | Where-Object { $_ -like '*Markdig.dll' }) -or
    !($references | Where-Object { $_ -like '*ProjectDependency.dll' }) -or
    !($references | Where-Object { $_ -match '[/\\]ref[/\\].*System.Runtime.dll$' }) -or
    !($references | Where-Object { $_ -like '*Microsoft.AspNetCore.Http.Abstractions.dll' })) {
    throw 'Inspection must receive compile references, including target framework reference assemblies.'
}
$tool = Join-Path $cache "controlbatyr.inspection/$version/tools/net10.0/any/ControlBatyr.Inspection.dll"
$toolConfig = Get-Content ([IO.Path]::ChangeExtension($tool, '.runtimeconfig.json')) -Raw
if ($toolConfig.Contains('Microsoft.AspNetCore.App')) {
    throw 'Inspection must not require the product shared framework.'
}
Write-Output 'PASS: compile and framework reference assemblies generate documents; the tool requires only Microsoft.NETCore.App.'
if ((Test-Path (Join-Path $output 'ControlBatyr.Inspection.dll')) -or
    (Get-Content (Join-Path $output 'Consumer.deps.json') -Raw).Contains('ControlBatyr.Inspection')) {
    throw 'Inspection must not be a consumer runtime dependency.'
}
Invoke-Dotnet run --project (Join-Path $consumer 'Runner/Runner.csproj') "-p:ControlBatyrPackageVersion=$version" "-p:RestorePackagesPath=$cache"

foreach ($selection in 'model', 'markdown') {
    $selectedDirectory = Join-Path $consumer "$selection-docs"
    Invoke-Dotnet build $project --no-restore "-p:ControlBatyrPackageVersion=$version" "-p:ControlBatyrOutputs=$selection" "-p:ControlBatyrDocumentationDirectory=$selectedDirectory"
    $files = @(Get-ChildItem $selectedDirectory -File | Where-Object Name -NE '.controlbatyr-generated')
    if (($selection -eq 'model' -and ($files.Count -ne 1 -or $files[0].Name -ne 'business-api.json')) -or
        ($selection -eq 'markdown' -and ($files.Count -eq 0 -or @($files | Where-Object Extension -NE '.md').Count -ne 0))) {
        throw "The packaged target did not select only $selection."
    }
}
$diagramDirectory = Join-Path $consumer 'diagram-docs'
Invoke-Dotnet build $project --no-restore "-p:ControlBatyrPackageVersion=$version" '-p:ControlBatyrOutputs=markdown%3Bmermaid' "-p:ControlBatyrDocumentationDirectory=$diagramDirectory"
$diagram = Get-Content (Join-Path $diagramDirectory 'ticket.md') -Raw
if (!$diagram.Contains('## Diagram') -or !$diagram.Contains('classDiagram') -or
    !$diagram.Contains('%% @arch/1 type id="A:Consumer|T:PackageSmoke.TicketManager"')) {
    throw 'The packaged Mermaid output must embed an identified class diagram in the domain overview.'
}
$mermaidDirectory = Join-Path $consumer 'mermaid-only-docs'
$mermaidOnly = & dotnet build $project --no-restore "-p:ControlBatyrPackageVersion=$version" '-p:ControlBatyrOutputs=mermaid' "-p:ControlBatyrDocumentationDirectory=$mermaidDirectory" 2>&1
if ($LASTEXITCODE -ne 0 -or (Test-Path $mermaidDirectory) -or ($mermaidOnly -join "`n") -notmatch 'mermaid requires markdown') {
    $mermaidOnly | Write-Output
    throw 'Mermaid alone must write nothing and explain that Markdown is required.'
}
Write-Output 'PASS: packaged Mermaid embeds diagrams with Markdown; Mermaid alone writes nothing and explains why.'
$unknown = & dotnet build $project --no-restore "-p:ControlBatyrPackageVersion=$version" '-p:ControlBatyrOutputs=unknown' 2>&1
if ($LASTEXITCODE -eq 0 -or ($unknown -join "`n") -notmatch 'Unknown ControlBatyrOutputs.*unknown.*Known names: markdown, model') {
    $unknown | Write-Output
    throw 'The packaged target must reject unknown outputs and list known names.'
}
$emptyDirectory = Join-Path $consumer 'empty-docs'
Invoke-Dotnet build $project --no-restore "-p:ControlBatyrPackageVersion=$version" '-p:ControlBatyrOutputs=' "-p:ControlBatyrDocumentationDirectory=$emptyDirectory"
$projectText = Get-Content $project -Raw
try {
    Set-Content $project ($projectText.Replace('</Project>', '<PropertyGroup><ControlBatyrOutputs></ControlBatyrOutputs></PropertyGroup></Project>'))
    Invoke-Dotnet build $project --no-restore "-p:ControlBatyrPackageVersion=$version" '-p:ControlBatyrCheckDocuments=true' "-p:ControlBatyrDocumentationDirectory=$emptyDirectory"
} finally { Set-Content $project $projectText }
if (Test-Path $emptyDirectory) { throw 'An empty outputs property must write and check nothing.' }
Write-Output 'PASS: packaged outputs select model or Markdown, reject unknown names, and accept empty command-line and project settings.'

Invoke-Dotnet build $project --no-restore "-p:ControlBatyrPackageVersion=$version" "-p:ControlBatyrCheckDocuments=true"
Add-Content $document 'Stale document'
$stale = & dotnet build $project --no-restore "-p:ControlBatyrPackageVersion=$version" "-p:ControlBatyrCheckDocuments=true" 2>&1
if ($LASTEXITCODE -eq 0 -or ($stale -join "`n") -notmatch 'documents are stale.*rebuild and commit' -or
    !(Get-Content $document -Raw).Contains('Stale document')) {
    $stale | Write-Output
    throw 'Document checking must reject stale documents without rewriting them.'
}
Invoke-Dotnet build $project --no-restore "-p:ControlBatyrPackageVersion=$version"
Write-Output 'PASS: check mode accepts current documents and rejects stale documents without writing.'

Invoke-Dotnet restore $project --configfile (Join-Path $consumer 'NuGet.Config') --packages $cache "-p:ControlBatyrPackageVersion=$version" "-p:UseRules=true"
Invoke-Dotnet build $project --no-restore "-p:ControlBatyrPackageVersion=$version" "-p:UseRules=true"
Write-Output 'PASS: internal manager operations are documented with an ASP.NET Core framework dependency, with and without Rules.'
$libraryDirectory = Join-Path $consumer 'docs/api'
$libraryArgs = @('build', $project, '--no-restore', "-p:ControlBatyrPackageVersion=$version", '-p:UseRules=true',
    '-p:ControlBatyrProfile=library', '-p:ControlBatyrOutputs=markdown%3Bmodel%3Bmermaid')
$library = & dotnet @libraryArgs 2>&1
$libraryOutput = $library -join [Environment]::NewLine
if ($LASTEXITCODE -ne 0 -or $libraryOutput -notmatch 'mermaid is ignored in the library profile' -or
    $libraryOutput -notmatch 'Rules are ignored in the library profile') {
    $library | Write-Output
    throw 'The packaged library profile must report and ignore Mermaid and Rules.'
}
$libraryModel = Get-Content (Join-Path $libraryDirectory 'business-api.json') -Raw | ConvertFrom-Json
$description = $libraryModel.Domains[0].Operations | Where-Object { $_.Node.Name -eq 'Description' }
if ($libraryModel.Domains.Count -ne 1 -or $libraryModel.Domains[0].Name -ne 'TicketCatalog' -or
    $description.Requirements[0].Node.Id -ne 'A:Consumer|M:PackageSmoke.LibraryRequirements.Catalog_description_identifies_the_event' -or
    (Get-Content (Join-Path $libraryDirectory 'ticketcatalog.md') -Raw).Contains('## Diagram')) {
    throw 'The packaged library profile must document the direct project reference and link the generating project requirement.'
}
Invoke-Dotnet @libraryArgs '-p:ControlBatyrCheckDocuments=true'
Write-Output 'PASS: the packaged library profile documents the project reference, links its requirement and checks the documents.'
Invoke-Dotnet restore $project --configfile (Join-Path $consumer 'NuGet.Config') --packages $cache "-p:ControlBatyrPackageVersion=$version"

$consumerSource = Join-Path $consumer 'Consumer.cs'
$originalSource = Get-Content $consumerSource -Raw
try {
    Set-Content $consumerSource ($originalSource.Replace('public sealed record Ticket(int Id);',
        'public sealed record Ticket(int Id) { public Microsoft.AspNetCore.Http.SameSiteMode Mode { get; init; } }'))
    Invoke-Dotnet build $project --no-restore "-p:ControlBatyrPackageVersion=$version"
    if (!(Get-Content $reference -Raw).Contains('SameSiteMode')) {
        throw 'A model using a product-only shared framework type must be documented.'
    }
} finally { Set-Content $consumerSource $originalSource }
Invoke-Dotnet build $project --no-restore "-p:ControlBatyrPackageVersion=$version"
Write-Output 'PASS: an ASP.NET model type is documented without an ASP.NET framework dependency in the tool.'

Add-Content (Join-Path $consumer 'Consumer.cs') @'

[ObjectModel]
public sealed class BrokenModel
{
    public int Value { get; set; }
}

public static class UnattachedRequirements
{
    [Requirement<TicketManager>("Missing")]
    public static void Missing_operation_is_ignored() { }
}
'@
Invoke-Dotnet build $project --no-restore "-p:ControlBatyrPackageVersion=$version"
if ((Get-Content $reference -Raw).Contains('Missing operation is ignored')) {
    throw 'A requirement targeting a missing operation must not appear in documents.'
}
Write-Output 'PASS: without Rules, a mutable model and an invalid requirement target build successfully.'
Invoke-Dotnet restore $project --configfile (Join-Path $consumer 'NuGet.Config') --packages $cache "-p:ControlBatyrPackageVersion=$version" "-p:UseRules=true"
$failure = & dotnet build $project --no-restore "-p:ControlBatyrPackageVersion=$version" "-p:UseRules=true" 2>&1
$failureCode = $LASTEXITCODE
if ($failureCode -eq 0 -or ($failure -join "`n") -notmatch 'CB0006:.*BrokenModel' -or
    ($failure -join "`n") -notmatch 'CB0007:.*Missing_operation_is_ignored') {
    $failure | Write-Output
    throw 'Packaged rules must reject a mutable model with CB0006 and an invalid target with CB0007.'
}
Write-Output 'PASS: with Rules, the same consumer fails with CB0006 and CB0007.'
if ((Test-Path (Join-Path $output 'ControlBatyr.Rules.dll')) -or
    (Get-Content (Join-Path $output 'Consumer.deps.json') -Raw).Contains('ControlBatyr.Rules')) {
    throw 'Rules must not be a consumer runtime dependency.'
}
Write-Output 'PASS: generated index, manager, model and requirement documentation; no inspection runtime dependency.'
$packages.Name | Write-Output
Write-Output 'PASS: packaged Connections delivers events; base attributes have no package dependencies; JSON model is manifest-owned.'
Write-Output 'Package smoke test passed.'
exit 0
