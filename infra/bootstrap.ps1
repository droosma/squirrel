# One-time setup for the deploy workflow. Safe to run again (every step checks first).
# Creates the resource group, a user-assigned identity with a GitHub OIDC federated credential,
# Contributor on the resource group only, and the GitHub environment "production" with its variables.
# Needs: az (logged in, Owner or User Access Administrator on the subscription) and gh (logged in).
# Usage: ./infra/bootstrap.ps1 -Subscription <subscription id>. The id is not in the repository (REL-3).
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$Subscription,
    [string]$ResourceGroup = 'rg-squirrel-prod',
    [string]$Location = 'westeurope',
    [string]$IdentityName = 'id-squirrel-github',
    [string]$Repo = 'droosma/squirrel',
    [string]$Environment = 'production'
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

function Invoke-Az { az @args --subscription $Subscription --only-show-errors }

Write-Host "Resource group $ResourceGroup"
Invoke-Az group create --name $ResourceGroup --location $Location --tags app=squirrel --output none

Write-Host "Identity $IdentityName"
Invoke-Az identity create --name $IdentityName --resource-group $ResourceGroup --location $Location --output none
$identity = Invoke-Az identity show --name $IdentityName --resource-group $ResourceGroup --output json | ConvertFrom-Json

# GitHub can use an immutable subject with owner and repo ids (repo:owner@id/repo@id), so ask GitHub for the prefix.
$prefix = gh api "repos/$Repo/actions/oidc/customization/sub" --jq .sub_claim_prefix
$subject = "${prefix}:environment:$Environment"
Write-Host "Federated credential for $subject"
# Create is a PUT, so this also replaces an older subject.
Invoke-Az identity federated-credential create --name 'github-production' --identity-name $IdentityName `
    --resource-group $ResourceGroup --issuer 'https://token.actions.githubusercontent.com' `
    --subject $subject --audiences 'api://AzureADTokenExchange' --output none

$scope = Invoke-Az group show --name $ResourceGroup --query id --output tsv
$assigned = Invoke-Az role assignment list --scope $scope --role Contributor `
    --query "[?principalId=='$($identity.principalId)'].id" --output tsv
if (-not $assigned) {
    Write-Host "Contributor on $scope"
    # A new identity can take a few seconds to replicate, so retry.
    for ($attempt = 1; ; $attempt++) {
        try {
            Invoke-Az role assignment create --assignee-object-id $identity.principalId --assignee-principal-type ServicePrincipal `
                --role Contributor --scope $scope --output none
            break
        }
        catch {
            if ($attempt -ge 5) { throw }
            Start-Sleep -Seconds (10 * $attempt)
        }
    }
}

Write-Host "GitHub environment $Environment and variables"
gh api --method PUT "repos/$Repo/environments/$Environment" --silent
gh variable set AZURE_CLIENT_ID --repo $Repo --env $Environment --body $identity.clientId
gh variable set AZURE_TENANT_ID --repo $Repo --env $Environment --body $identity.tenantId
gh variable set AZURE_SUBSCRIPTION_ID --repo $Repo --env $Environment --body $Subscription

Write-Host 'Bootstrap done.'
