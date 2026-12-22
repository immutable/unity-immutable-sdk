# Masks the access token prefix and the partly hidden serial that Unity's license
# client prints, because the Actions logs and artifacts are public. Same rules as
# mask-license-token.sh, for the Windows runner. Rewrites each file given in place.
# A missing file is skipped. A file that cannot be rewritten, or still holds a
# license line afterwards, prints ::error:: with its name (never its content) and
# the script exits 1. Dot-source it to get the functions without touching any file;
# the error is then only printed and $script:licenseMaskFailed is set.
#
# Latin-1 keeps every byte outside the masked text exactly as it was, and
# [^\x00-\x1f\x7f] stops the serial rule before a CR so CRLF lines stay CRLF.

param([Parameter(ValueFromRemainingArguments = $true)][string[]]$Path)

$script:licenseMaskFailed = $false

function Hide-LicenseSecret {
    param([string]$Text)
    $Text = $Text -creplace '(updated the access token )[^ \t\r\n\f\v]+', '${1}<redacted>'
    $Text -creplace '(Serial number assigned to( \(masked\))?: |ULF license with serial number : )[^\x00-\x1f\x7f]*', '${1}<redacted>'
}

function Read-Latin1Text {
    param([System.IO.Stream]$Stream)
    $bytes = New-Object byte[] $Stream.Length
    $read = 0
    while ($read -lt $bytes.Length) {
        $n = $Stream.Read($bytes, $read, $bytes.Length - $read)
        if ($n -le 0) { break }
        $read += $n
    }
    [System.Text.Encoding]::GetEncoding(28591).GetString($bytes, 0, $read)
}

function Hide-LicenseSecretInFile {
    param([string]$File)
    if (-not (Test-Path -LiteralPath $File -PathType Leaf)) { return }
    try {
        # Shared access, so a Unity that is still running does not block the file.
        $reader = [System.IO.File]::Open($File, 'Open', 'Read', 'ReadWrite')
        try {
            $text = Read-Latin1Text $reader
        } finally {
            $reader.Dispose()
        }
        $masked = Hide-LicenseSecret $text
        # An already masked file is left alone, so one that cannot be written is fine.
        if ($masked -ne $text) {
            $writer = [System.IO.File]::Open($File, 'Open', 'ReadWrite', 'ReadWrite')
            try {
                $out = [System.Text.Encoding]::GetEncoding(28591).GetBytes($masked)
                $writer.SetLength(0)
                $writer.Write($out, 0, $out.Length)
            } finally {
                $writer.Dispose()
            }
            $check = [System.IO.File]::Open($File, 'Open', 'Read', 'ReadWrite')
            try {
                $after = Read-Latin1Text $check
            } finally {
                $check.Dispose()
            }
            if ((Hide-LicenseSecret $after) -ne $after) { throw 'a license line is still in the file' }
        }
    } catch {
        $script:licenseMaskFailed = $true
        # The exception text names the full path, so only the name given is printed.
        Write-Output "::error::Could not mask the license token and serial in $File"
    }
}

foreach ($f in $Path) { Hide-LicenseSecretInFile $f }
if ($Path -and $script:licenseMaskFailed) { exit 1 }
