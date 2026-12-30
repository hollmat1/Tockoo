#!/usr/bin/env bash
# Prints the first VM size that this subscription may create in the group's region. Checks only; creates nothing.
# Uses GROUP, VM, SIZE, VM_PASSWORD and MY_IP from the environment. SIZE is a size name or "auto".
set -euo pipefail
sizes=$SIZE
if [ "$SIZE" = auto ]; then
  # An existing VM keeps its size. Otherwise: 2 cores and 8 GB each, cheapest first.
  sizes=$(az vm show -g "$GROUP" -n "$VM" --query hardwareProfile.vmSize -o tsv 2>/dev/null || true)
  sizes=${sizes:-Standard_B2as_v2 Standard_B2s_v2 Standard_B2ms Standard_D2as_v5 Standard_D2as_v4 Standard_D2s_v5 Standard_D2s_v3 Standard_D2as_v6 Standard_D2s_v6}
fi
for size in $sizes; do
  if error=$(az deployment group validate -g "$GROUP" -f "$(dirname "$0")/vm.bicep" -o none \
      -p vmSize="$size" adminPassword="$VM_PASSWORD" allowedIp="$MY_IP" shutdownTime=0000 2>&1); then
    echo "$size"; exit 0
  fi
  if ! grep -qE 'QuotaExceeded|SkuNotAvailable|NotAvailableForSubscription' <<<"$error"; then echo "$error" >&2; exit 1; fi
  echo "$size is not available to this subscription in this region." >&2
done
echo "::error::None of the sizes can be created. Ask Azure for quota, or connect another region; see docs/azure-vm.md." >&2
exit 1
