# Subscription-level resource provider registrations this stack needs that were
# NotRegistered at the brief 01/02 inventory. Free; done once. Note that
# `terraform destroy` unregisters them again (harmless once nothing uses them).

resource "azurerm_resource_provider_registration" "durable_task" {
  name = "Microsoft.DurableTask"
}

resource "azurerm_resource_provider_registration" "cost_exports" {
  name = "Microsoft.CostManagementExports"
}
