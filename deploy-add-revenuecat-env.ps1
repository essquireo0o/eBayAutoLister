# Adds the two RevenueCat secrets to the server's EXISTING env file, and touches nothing else in it.
#
#   REVENUECAT_WEBHOOK_AUTH  = web-credentials.json -> revenuecat.webhook_auth
#   REVENUECAT_SECRET_KEY    = web-credentials.json -> revenuecat.secret_key
#
# This exists because deploy-make-env.ps1 + deploy-push-env.sh REPLACE the whole file, and the live
# file holds keys that script no longer knows about. This one merges: it backs the file up beside
# itself (.pre-revenuecat-<timestamp>), drops any REVENUECAT_* lines already there, and appends the
# current two. Run it twice and the file is the same as after once.
#
# Nothing here prints a secret. The values travel over ssh stdin — never as an argument to a
# command, where ps would show them — and the local temp copy is deleted afterwards.
#
#   pwsh -File deploy-add-revenuecat-env.ps1                     # production's /etc/ing-listing-engine/.env
#   pwsh -File deploy-add-revenuecat-env.ps1 -EnvFile /etc/ing-listing-engine/staging-revenuecat.env
#
# A container reads its env file only when it is CREATED, so this changes nothing that is running
# until the next `docker compose up -d --force-recreate`.
param(
    [string]$EnvFile = '/etc/ing-listing-engine/.env',
    [string]$Server  = 'root@5.222.78.231',
    [string]$Key     = (Join-Path $env:USERPROFILE '.ssh\ing_hetzner')
)

$ErrorActionPreference = 'Stop'

if ($EnvFile -notmatch '^/etc/ing-listing-engine/[A-Za-z0-9._-]+$') { throw "EnvFile must be a file directly under /etc/ing-listing-engine/" }

$webCredPath = "C:\Users\nsquires\.claude\projects\C--Users-nsquires-source-repos-ING-eBay-AutoLister\web-credentials.json"
$web = Get-Content $webCredPath -Raw | ConvertFrom-Json

$webhook = [string]$web.revenuecat.webhook_auth
$secret  = [string]$web.revenuecat.secret_key
if ([string]::IsNullOrWhiteSpace($webhook)) { throw "No revenuecat.webhook_auth in $webCredPath" }
if ([string]::IsNullOrWhiteSpace($secret))  { throw "No revenuecat.secret_key in $webCredPath" }
if ("$webhook$secret" -match "[`r`n]")      { throw "A RevenueCat value contains a line break" }

# LF line endings and no BOM: a CR on the end of a value becomes part of the value on the server.
$tmp = Join-Path $env:TEMP ("ing-revenuecat-" + [guid]::NewGuid().ToString('N') + ".env")
$fragment = "REVENUECAT_WEBHOOK_AUTH=$webhook`nREVENUECAT_SECRET_KEY=$secret`n"
[System.IO.File]::WriteAllText($tmp, $fragment, (New-Object System.Text.UTF8Encoding($false)))

# The merge, run on the server with the fragment arriving on stdin.
$remote = @"
set -eu; umask 077; f='$EnvFile'
if [ -s "`$f" ]; then cp -p "`$f" "`$f.pre-revenuecat-`$(date +%Y%m%d%H%M%S)"; else : > "`$f"; fi
{ grep -v '^REVENUECAT_' "`$f" | sed -e '`$a\' || true; cat; } > "`$f.new"
mv "`$f.new" "`$f"; chown root:root "`$f"; chmod 600 "`$f"
echo "keys now in `$f: `$(grep -c '^[A-Za-z0-9_]*=' "`$f") (RevenueCat: `$(grep -c '^REVENUECAT_' "`$f"))"
echo "CR check (should be 0): `$(grep -c `$'\r' "`$f" || true)"
stat -c '%a %U:%G %n' "`$f"
"@ -replace "`r", ''

try {
    $p = Start-Process -FilePath ssh -NoNewWindow -Wait -PassThru -RedirectStandardInput $tmp `
        -ArgumentList @('-i', "`"$Key`"", '-o', 'StrictHostKeyChecking=accept-new', $Server, "`"$($remote -replace '"', '\"')`"")
    if ($p.ExitCode -ne 0) { throw "ssh exited $($p.ExitCode) - the server file was not changed (or only its .new sibling was written)" }
}
finally {
    Remove-Item -Force $tmp -ErrorAction SilentlyContinue
}

"webhook auth length: $($webhook.Length); secret key length: $($secret.Length)"
"added to ${Server}:$EnvFile - recreate the container that reads it for this to take effect"
