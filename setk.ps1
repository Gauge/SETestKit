# PowerShell runs this before setk.cmd, so quoted arguments reach Python intact.
$setk = Join-Path $PSScriptRoot 'setk'
$argv = $args
# Windows PowerShell and pwsh before 7.3 pass embedded quotes on unescaped: quote each argument here.
# Windows PowerShell re-wraps an argument when it counts \" as a quote, so there a quote becomes "".
$mode = Get-Variable PSNativeCommandArgumentPassing -ValueOnly -ErrorAction Ignore
if (-not $mode -or $mode -eq 'Legacy') {
    $quote = if ($PSVersionTable.PSEdition -eq 'Core') { '\"' } else { '""' }
    $argv = @($args | ForEach-Object { '"' + ("$_" -replace '(\\*)"', "`$1`$1$quote" -replace '(\\+)$', '$1$1') + '"' })
}
$global:LASTEXITCODE = 1
if (Get-Command py -CommandType Application -ErrorAction Ignore) {
    & py -3 $setk @argv
} else {
    & python $setk @argv
}
exit $LASTEXITCODE
