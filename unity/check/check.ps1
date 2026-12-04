# Checks unity/Jcreatepp without Unity (Windows, .NET Framework's csc, C# 5):
#   1. the setup code compiles against Stubs.cs (Unity / CCK API signatures it uses)
#   2. ScriptAnalysis edge cases, and ScriptAnalysis over the real-device kit scripts
#   3. (with -JintDir) the preview, block core and block editor code compiles against Stubs.cs +
#      PreviewStubs.cs + BlocksStubs.cs + the real Jint,
#      and SimHost.cs runs the simulator bundle on the real Jint: the kit scripts give the same
#      result as Node (expected.js), and stops / errors behave as designed (SimHostCheck.cs)
#   4. (with -JintDir) CoreHost.cs runs the block core bundle on the real Jint: every case converts
#      exactly like Node (expected-core.js), parts add the same way, shadow blocks convert, the block
#      editor's palette and shapes come out like Node, a broken core stops (CoreHostCheck.cs)
# This does not replace a check in Unity: Unity's own APIs are only stubs here.
#
# Usage (from the repository root):
#   powershell -ExecutionPolicy Bypass -File unity\check\check.ps1
#   powershell -ExecutionPolicy Bypass -File unity\check\check.ps1 -JintDir <folder>
# <folder> holds the .NET Framework builds from NuGet: Jint.dll (4.17.0, lib/net462),
# Acornima.dll (1.7.0, lib/net462), System.Memory.dll (4.5.5), System.Buffers.dll (4.5.1),
# System.Numerics.Vectors.dll (4.5.0), System.Runtime.CompilerServices.Unsafe.dll (6.0.0, lib/net461).
# Do not pass unity/Jcreatepp/Editor/Preview/Plugins: those are for Unity (.NET Standard 2.1),
# which this .NET Framework harness cannot load. This is not an error in the Unity package.
param([string]$JintDir)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$csc = Join-Path $fw 'csc.exe'
$out = Join-Path $env:TEMP 'jcreatepp-unity-check'
New-Item -ItemType Directory -Force $out | Out-Null

$setup = Get-ChildItem (Join-Path $root 'unity\Jcreatepp\Editor\*.cs') | ForEach-Object FullName
$preview = Get-ChildItem (Join-Path $root 'unity\Jcreatepp\Editor\Preview\*.cs') | ForEach-Object FullName
$core = Get-ChildItem (Join-Path $root 'unity\Jcreatepp\Editor\Core\*.cs') | ForEach-Object FullName
$blocks = Get-ChildItem (Join-Path $root 'unity\Jcreatepp\Editor\Blocks\*.cs') | ForEach-Object FullName
$analysis = Join-Path $root 'unity\Jcreatepp\Editor\ScriptAnalysis.cs'
$stubs = @((Join-Path $PSScriptRoot 'Stubs.cs'), (Join-Path $PSScriptRoot 'PreviewStubs.cs'), (Join-Path $PSScriptRoot 'BlocksStubs.cs'))

& $csc -nologo -target:library -langversion:5 -warn:4 -codepage:65001 "-out:$out\setup.dll" $stubs $setup
if ($LASTEXITCODE -ne 0) { throw 'setup code does not compile' }
Write-Output 'compile (setup): ok'

& $csc -nologo -langversion:5 -codepage:65001 "-out:$out\MotionFilePairCheck.exe" (Join-Path $PSScriptRoot 'MotionFilePairCheck.cs') (Join-Path $root 'unity\Jcreatepp\Editor\Blocks\MotionFilePair.cs')
if ($LASTEXITCODE -ne 0) { throw 'paired save checks do not compile' }
& "$out\MotionFilePairCheck.exe" "$out\pair-cases"
if ($LASTEXITCODE -ne 0) { throw 'paired save checks failed' }

& $csc -nologo -langversion:5 -codepage:65001 "-out:$out\edge.exe" (Join-Path $PSScriptRoot 'EdgeCases.cs') $analysis
& "$out\edge.exe"
if ($LASTEXITCODE -ne 0) { throw 'edge cases failed' }
& $csc -nologo -langversion:5 -codepage:65001 "-out:$out\analyze.exe" (Join-Path $PSScriptRoot 'AnalyzeKit.cs') $analysis
& "$out\analyze.exe" (Join-Path $root 'test\realdevice\scripts')

if (-not $JintDir) {
    Write-Output 'preview: skipped (pass -JintDir to compile the preview and run SimHost on the real Jint)'
    return
}

Get-ChildItem (Join-Path $JintDir '*.dll') | Copy-Item -Destination $out -Force
& $csc -nologo -langversion:5 "-out:$out\FrameworkDependencyCheck.exe" (Join-Path $PSScriptRoot 'FrameworkDependencyCheck.cs')
if ($LASTEXITCODE -ne 0) { throw 'framework dependency check does not compile' }
& "$out\FrameworkDependencyCheck.exe" $JintDir
if ($LASTEXITCODE -ne 0) { throw 'Use .NET Framework DLLs for -JintDir (see the package versions at the top of this script).' }
$gac = Join-Path $env:WINDIR 'Microsoft.NET\assembly\GAC_MSIL'
$netstandard = (Get-ChildItem (Join-Path $gac 'netstandard\*\netstandard.dll') | Select-Object -First 1).FullName
$runtime = (Get-ChildItem (Join-Path $gac 'System.Runtime\*\System.Runtime.dll') | Select-Object -First 1).FullName
$refs = @("-r:$out\Jint.dll", "-r:$out\Acornima.dll", "-r:$netstandard", "-r:$runtime", '-r:System.Numerics.dll')

& $csc -nologo -target:library -langversion:5 -warn:4 -codepage:65001 "-out:$out\preview.dll" @refs $stubs $setup $preview $core $blocks
if ($LASTEXITCODE -ne 0) { throw 'preview code does not compile' }
Write-Output 'compile (preview): ok'

& $csc -nologo -langversion:5 -codepage:65001 "-out:$out\BeginnerTemplatesCheck.exe" @refs $stubs $setup $preview $core $blocks (Join-Path $PSScriptRoot 'BeginnerTemplatesCheck.cs')
if ($LASTEXITCODE -ne 0) { throw 'beginner templates do not compile' }
& "$out\BeginnerTemplatesCheck.exe" "$out\beginner-cases"
if ($LASTEXITCODE -ne 0) { throw 'beginner preview isolation failed' }
node (Join-Path $PSScriptRoot 'beginner-templates.js') "$out\beginner-cases"
if ($LASTEXITCODE -ne 0) { throw 'beginner template conversion failed' }

& $csc -nologo -langversion:5 -codepage:65001 "-out:$out\SimHostCheck.exe" @refs (Join-Path $PSScriptRoot 'SimHostCheck.cs') (Join-Path $root 'unity\Jcreatepp\Editor\Preview\SimHost.cs')
if ($LASTEXITCODE -ne 0) { throw 'SimHostCheck does not compile' }
Copy-Item (Join-Path $PSScriptRoot 'SimHostCheck.exe.config') "$out\SimHostCheck.exe.config" -Force
node (Join-Path $PSScriptRoot 'expected.js') "$out\expected.txt"
& "$out\SimHostCheck.exe" (Join-Path $root 'unity\Jcreatepp\Editor\Preview\Sim\jcreatepp-sim.txt') (Join-Path $root 'test\realdevice\scripts') "$out\expected.txt"
if ($LASTEXITCODE -ne 0) { throw 'SimHost checks failed' }

# Every Core file but CoreBundle.cs (it finds the bundle through UnityEditor's AssetDatabase).
$coreHost = $core | Where-Object { (Split-Path -Leaf $_) -ne 'CoreBundle.cs' }
& $csc -nologo -langversion:5 -codepage:65001 "-out:$out\CoreHostCheck.exe" @refs (Join-Path $PSScriptRoot 'CoreHostCheck.cs') $coreHost
if ($LASTEXITCODE -ne 0) { throw 'CoreHostCheck does not compile' }
Copy-Item (Join-Path $PSScriptRoot 'SimHostCheck.exe.config') "$out\CoreHostCheck.exe.config" -Force
node (Join-Path $PSScriptRoot 'expected-core.js') "$out\core-cases"
& "$out\CoreHostCheck.exe" (Join-Path $root 'unity\Jcreatepp\Editor\Core\jcreatepp-core.txt') "$out\core-cases"
if ($LASTEXITCODE -ne 0) { throw 'CoreHost checks failed' }
