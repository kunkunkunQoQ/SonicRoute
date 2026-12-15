param([Parameter(Mandatory)][ValidateSet('Wpf','Native')][string]$Mode,
      [Parameter(Mandatory)][ValidateSet('Full','Lite')][string]$Edition,
      [Parameter(Mandatory)][string]$Executable,[string]$OutputDirectory,[string]$WpfHook,
      [switch]$Reuse,[switch]$KeepHistory)
$ErrorActionPreference='Stop'
$repoRoot=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
. (Join-Path $repoRoot 'packaging\WorkspaceOutputs.ps1')
$outputsRoot=Resolve-WorkspaceOutputsRoot -StartPath $repoRoot
$folder=Resolve-ManagedRunDirectory -OutputsRoot $outputsRoot -SlotName ("measure-private-$Mode-$Edition") -ExplicitDirectory $OutputDirectory -Reuse:$Reuse -KeepHistory:$KeepHistory -AlreadyExistsMessage 'Select a new output directory for each run.'
if (!('PrivateDesktopLauncher' -as [type])) { Add-Type -Path (Join-Path $PSScriptRoot 'PrivateDesktopLauncher.cs') }
$values=@('-NoProfile','-NonInteractive','-File',(Join-Path $PSScriptRoot 'Measure-Product.ps1'),'-Mode',$Mode,'-Edition',$Edition,'-Executable',(Get-Item $Executable).FullName,'-OutputDirectory',$folder,'-Desktop','Private','-ProfilePath',(Join-Path $PSScriptRoot 'Idle-UnboundProfile.json'))
if($WpfHook){$values+=@('-WpfHook',(Get-Item $WpfHook).FullName)}
$arguments=($values|ForEach-Object{if($_ -match '["\r\n]' -or $_.EndsWith('\')){throw 'Invalid launcher argument.'};'"'+$_+'"'}) -join ' '
$status=[PrivateDesktopLauncher]::Run([Environment]::ProcessPath,$arguments,$PSScriptRoot,60000)
if($status -ne 0 -or !(Test-Path (Join-Path $folder 'metrics.json'))){throw "Isolated desktop measurement failed ($status)."}
