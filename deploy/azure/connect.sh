#!/usr/bin/env bash
# Lets the GitHub workflow "Azure test VM" sign in to your subscription. Run once in Azure Cloud Shell (Bash). Creates nothing that costs money.
#   bash connect.sh [region]      for example: bash connect.sh uksouth
set -euo pipefail
region=${1:-eastus}
# GitHub's permanent subject for this repository: owner and repository with their numeric IDs. A fork needs its own values.
subject=${GITHUB_SUBJECT:-repo:hollmat1@1608185/Tockoo@1513070556:environment:azure}

echo "Subscription: $(az account show --query name -o tsv)   Region: $region"
for p in Microsoft.Compute Microsoft.Network Microsoft.DevTestLab Microsoft.ManagedIdentity; do az provider register -n $p --wait -o none; done
# The identity lives in its own group, so that deleting the VM does not delete the connection.
az group create -n tockoo-setup -l "$region" -o none
az group create -n tockoo-vm -l "$region" -o none
az identity create -g tockoo-setup -n tockoo-github -l "$region" -o none
az identity federated-credential create -g tockoo-setup --identity-name tockoo-github -n github --issuer https://token.actions.githubusercontent.com \
  --subject "$subject" --audiences api://AzureADTokenExchange -o none
# Contributor on the VM's group only, not on the subscription.
az role assignment create --role Contributor --scope "$(az group show -n tockoo-vm --query id -o tsv)" \
  --assignee-object-id "$(az identity show -g tockoo-setup -n tockoo-github --query principalId -o tsv)" --assignee-principal-type ServicePrincipal -o none

echo
echo "Add these as secrets of the GitHub environment 'azure':"
echo "  AZURE_CLIENT_ID        $(az identity show -g tockoo-setup -n tockoo-github --query clientId -o tsv)"
echo "  AZURE_TENANT_ID        $(az account show --query tenantId -o tsv)"
echo "  AZURE_SUBSCRIPTION_ID  $(az account show --query id -o tsv)"
