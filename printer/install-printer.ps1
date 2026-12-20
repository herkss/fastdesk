# Administrator setup of the FastDesk virtual printer (equivalent to `FastDeskPrinter.exe install`).
#Requires -RunAsAdministrator
$port = '\\.\pipe\FastDeskPrinter'
if (-not (Get-PrinterPort -Name $port -ErrorAction SilentlyContinue)) { Add-PrinterPort -Name $port }
if (-not (Get-Printer -Name 'FastDesk' -ErrorAction SilentlyContinue)) {
    Add-Printer -Name 'FastDesk' -DriverName 'Microsoft Print To PDF' -PortName $port
}
Write-Host "FastDesk printer installed. Start FastDeskPrinter.exe (run) in each user session."
