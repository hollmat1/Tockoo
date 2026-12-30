# Try Tockoo on an Azure VM

The GitHub workflow **Azure test VM** creates a small Windows VM in your subscription, installs Tockoo on it and has Azure switch it off after a few hours. You connect with Remote Desktop and use the dashboard there.

## What it costs

| | While the VM is on | While it is off |
|---|---|---|
| VM (2 cores, 8 GB, Windows) | about $0.08 to $0.12 an hour for a B size, about $0.20 for a D size | nothing |
| Disk and IP address | about $13 a month | about $13 a month |

The workflow picks the cheapest size your subscription allows and names it in its summary. These are rough figures that vary by region; check the [Azure price calculator](https://azure.microsoft.com/pricing/calculator/). To pay nothing between tests, run the workflow with **delete**; the next **deploy** builds everything again. A [budget alert](https://learn.microsoft.com/azure/cost-management-billing/costs/tutorial-acm-create-budgets) on the subscription is a good safety net.

## Connect GitHub to Azure (once)

No Azure password is stored in GitHub. Azure trusts this repository's `azure` environment, and only for one resource group.

1. In the [Azure portal](https://portal.azure.com) open **Cloud Shell**, choose **Bash**, check that it shows the right subscription, and run (choose a region near you):

   ```bash
   curl -sLO https://raw.githubusercontent.com/hollmat1/Tockoo/main/deploy/azure/connect.sh
   bash connect.sh uksouth
   ```

2. On GitHub open **Settings, Environments, New environment** and name it `azure`. Under *Deployment branches and tags* choose *Selected branches* and add `main`, so no other branch can use your subscription.
3. In that environment add these secrets:

   | Secret | Value |
   |---|---|
   | `AZURE_CLIENT_ID`, `AZURE_TENANT_ID`, `AZURE_SUBSCRIPTION_ID` | Printed by the script |
   | `VM_PASSWORD` | A new password for the VM: at least 12 characters, with upper and lower case letters, a digit and a symbol |
   | `MY_IP` | Your public IPv4 address, from a site such as https://ifconfig.me. Only this address can reach the VM. |

## Use it

Open **Actions, Azure test VM, Run workflow**:

| Action | What it does |
|---|---|
| **deploy** | Creates the VM if needed, switches it on, and installs or upgrades Tockoo. Allow about 20 minutes the first time. |
| **start** | Switches it on again and sets a new shutdown time |
| **stop** | Switches it off now |
| **delete** | Deletes the VM, its disk and its address |

Then:

1. In the Azure portal open the VM `tockoo-vm`, choose **Connect** and download the RDP file.
2. Open it and sign in as `tockoo` with your `VM_PASSWORD`.
3. On the desktop, open **Tockoo dashboard**. The key is in **Tockoo sign-in key.txt** beside it.
4. Continue with [step 4 of the quick start](quick-start.md#4-run-the-demo).

## Name and colour

**deploy** also asks for a name, such as `TEST`, and a colour for the dashboard. Leave them alone to keep what is there. [More](operations.md#tell-installations-apart).

## Update Tockoo on the VM

Double-click **Update Tockoo** on the VM's desktop and allow it to make changes. It looks up the newest version of `main` that passed all its tests, asks before it restarts Tockoo, and installs it. That takes a few minutes. Settings, DAGs, history and the sign-in key are kept, and it never installs an older version than the one you have.

Do it when no jobs are running. The restart waits 25 seconds for running jobs and then interrupts them.

A VM that was created before this shortcut existed gets it the next time you run the workflow with **deploy**.

## Telemetry on the VM

Double-click **Tockoo telemetry** on the desktop. [What it shows](quick-start.md#8-see-the-telemetry). The first time, Tockoo restarts.

## Switching off

Azure switches the VM off at the time shown in the workflow's summary, and at that same time every day. If you switch it on from the portal instead of with **start**, it therefore runs until that time comes round again, at most a day later. Scheduled DAGs do not run while the VM is off.

Shutting Windows down from inside the VM does **not** stop the charges. Use **stop**, or Stop in the portal.

## If something goes wrong

| You see | Do this |
|---|---|
| *No matching federated identity record found* | The message shows the subject GitHub sent. Run `GITHUB_SUBJECT='<that subject>' bash connect.sh <region>`. A fork always needs this. |
| *AuthorizationFailed* on the first run | Wait a few minutes; new permissions take time to spread |
| *None of the sizes can be created* | New subscriptions have a limit of zero for many VM families. In Cloud Shell, `az vm list-usage -l uksouth -o table` shows the limits for a region. Either ask for 2 cores in the portal under **Quotas, Compute** (small requests are usually approved within minutes), or enter a size from a family with a limit above zero when you run the workflow. |
| Remote Desktop cannot connect | Your address has probably changed. Update `MY_IP` and run **start**. |
| *Tockoo was not installed* | The log says which step failed. Running **deploy** again is safe. |

## Disconnect

Run in Cloud Shell. This deletes the VM and GitHub's access:

```bash
az group delete -n tockoo-vm
az group delete -n tockoo-setup
```
