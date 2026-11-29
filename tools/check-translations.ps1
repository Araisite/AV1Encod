# Vérifie les traductions de l'interface (lancé par build.ps1, donc aussi par la CI) :
#   - chaque texte T("…") du code C# et {l:T '…'} des fenêtres XAML (WPF et Avalonia) existe dans Resources\fr.json et Resources\es.json ;
#   - chaque traduction garde les mêmes {0}, {1:N1}… que le texte anglais (sinon plantage à l'affichage) ;
#   - pas de T($"…") : le texte traduit doit être fixe, les valeurs passent en paramètres : T("{0} file(s)", n).
# Les textes présents dans les JSON mais plus utilisés sont seulement signalés.
#   .\tools\check-translations.ps1          → contrôle
#   .\tools\check-translations.ps1 -List    → affiche aussi les textes manquants au format JSON, prêts à traduire
param([switch]$List)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$langs = 'fr', 'es'

function ConvertFrom-CSharpLiteral([string]$s) {
    [regex]::Replace($s, '\\(["\\nrt0])', { param($m)
        switch ($m.Groups[1].Value) { 'n' { "`n" } 'r' { "`r" } 't' { "`t" } '0' { [string][char]0 } default { $m.Groups[1].Value } } })
}

# *.axaml : fenêtres de la version macOS (dossier mac\, Avalonia), même syntaxe {l:T '…'}
$sources = Get-ChildItem $root -Recurse -File -Include *.cs, *.xaml, *.axaml |
    Where-Object { $_.FullName -notmatch '[\\/](bin|obj|dist|installer)[\\/]' }

$keys = [ordered]@{}
$errors = [System.Collections.Generic.List[string]]::new()
foreach ($f in $sources) {
    $text = [IO.File]::ReadAllText($f.FullName)
    $rel = $f.FullName.Substring($root.Length + 1)
    if ($f.Extension -eq '.cs') {
        foreach ($m in [regex]::Matches($text, '\bT\(\s*\$')) { $errors.Add("${rel} : T(`$`"…`") interdit, utilisez T(`"… {0}`", valeur)") }
        foreach ($m in [regex]::Matches($text, '\bT\(\s*"((?:[^"\\\r\n]|\\.)*)"')) { $keys[(ConvertFrom-CSharpLiteral $m.Groups[1].Value)] = $rel }
    }
    else {
        foreach ($m in [regex]::Matches($text, "\{l:T\s+'((?:[^'\\]|\\.)*)'\s*\}")) {
            $keys[[System.Net.WebUtility]::HtmlDecode(($m.Groups[1].Value -replace "\\(.)", '$1'))] = $rel
        }
    }
}

function Get-Placeholders([string]$s) {
    ([regex]::Matches($s, '(?<!\{)\{(\d+)(?:[,:][^}]*)?\}(?!\})') | ForEach-Object { $_.Value } | Sort-Object) -join ' '
}

foreach ($lang in $langs) {
    $file = Join-Path $root "Resources\$lang.json"
    $dict = @{}
    if (Test-Path $file) {
        (Get-Content $file -Raw -Encoding UTF8 | ConvertFrom-Json).PSObject.Properties | ForEach-Object { $dict[$_.Name] = $_.Value }
    }
    $missing = @($keys.Keys | Where-Object { -not $dict.ContainsKey($_) -or [string]::IsNullOrWhiteSpace($dict[$_]) })
    foreach ($k in $missing) { $errors.Add("$lang.json : traduction manquante pour `"$k`" ($($keys[$k]))") }
    foreach ($k in $keys.Keys | Where-Object { $dict.ContainsKey($_) }) {
        if ((Get-Placeholders $k) -ne (Get-Placeholders $dict[$k])) { $errors.Add("$lang.json : paramètres {…} différents pour `"$k`"") }
    }
    $unused = @($dict.Keys | Where-Object { -not $keys.Contains($_) })
    if ($unused.Count -gt 0) { Write-Warning "$lang.json : $($unused.Count) texte(s) plus utilisé(s) : $(($unused | Select-Object -First 5) -join ' | ')" }
    if ($List -and $missing.Count -gt 0) {
        "--- à traduire dans $lang.json :"
        $missing | ForEach-Object { '  {0}: {1},' -f (ConvertTo-Json $_), (ConvertTo-Json $_) }
    }
}

"{0} textes traduisibles, {1} langue(s) vérifiée(s)" -f $keys.Count, $langs.Count
if ($errors.Count -gt 0) {
    $errors | Select-Object -First 40 | ForEach-Object { Write-Host "  ✖ $_" -ForegroundColor Red }
    if ($errors.Count -gt 40) { Write-Host "  … et $($errors.Count - 40) autre(s)" -ForegroundColor Red }
    throw "Traductions incomplètes : $($errors.Count) problème(s)"
}
