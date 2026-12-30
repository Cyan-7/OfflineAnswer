# Shared, non-interactive regression gate. UI smoke tests run separately on a desktop.
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot '../tests/Regression/Regression.csproj'
& dotnet build $project -c Release --nologo
if ($LASTEXITCODE -ne 0) { throw 'Regression build failed.' }

# The default entry in Program.cs already invokes UpdateTests and ModelManagerTests.
foreach ($suite in @('', '--config-smoke')) {
    $options = @('run', '--project', $project, '-c', 'Release', '--no-build')
    if ($suite) { $options += @('--', $suite) }
    & dotnet @options
    if ($LASTEXITCODE -ne 0) { throw "Regression failed ($suite)." }
}
