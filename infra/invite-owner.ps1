# Creates a role invitation that gives the role "owner" to one Entra ID (aad) user on the Static Web App (DESIGN.md D10).
# Run after the first successful deploy. Open the printed link and sign in with that account to accept it.
# A new invitation for the same user replaces the roles of the earlier one.
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$UserEmail,
    [string]$Subscription = '0ba16683-450c-4a1d-94fa-a21435161400',
    [string]$ResourceGroup = 'rg-squirrel-prod',
    [string]$Name = 'swa-squirrel',
    [ValidateRange(1, 168)]
    [int]$ExpiresInHours = 48
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

$hostname = az staticwebapp show --name $Name --resource-group $ResourceGroup --subscription $Subscription `
    --query defaultHostname --output tsv
$invitation = az staticwebapp users invite --name $Name --resource-group $ResourceGroup --subscription $Subscription `
    --authentication-provider aad --user-details $UserEmail --roles owner --domain $hostname `
    --invitation-expiration-in-hours $ExpiresInHours --output json | ConvertFrom-Json

Write-Host "Invitation for $UserEmail (role owner, expires in $ExpiresInHours h):"
Write-Host $invitation.invitationUrl
