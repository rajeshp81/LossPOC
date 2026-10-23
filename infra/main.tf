data "azurerm_client_config" "current" {}

locals {
  # Deterministic 6-char suffix for globally unique names (hash, not the id itself).
  suffix = substr(md5(data.azurerm_client_config.current.subscription_id), 0, 6)
  base   = "${var.name_prefix}-${var.environment}"

  tags = {
    project = "${var.name_prefix}-${var.environment}"
    env     = var.environment
    owner   = var.owner
  }

  names = {
    resource_group  = "${local.base}-rg"
    ai              = "${local.base}-ai"
    ai_project      = "${local.base}-project"
    storage         = "${var.name_prefix}${var.environment}st${local.suffix}"
    sql_server      = "${local.base}-sql-${local.suffix}"
    sql_database    = "${var.name_prefix}${var.environment}"
    key_vault       = "${local.base}-kv-${local.suffix}"
    log_analytics   = "${local.base}-law"
    app_insights    = "${local.base}-appi"
    dts             = "${local.base}-dts"
    plan            = "${local.base}-plan"
    function_app    = "${local.base}-func-${local.suffix}"
    search          = "${local.base}-search"
    cost_export     = "${local.base}-daily-actual"
    static_web_app  = "${local.base}-web-${local.suffix}"
    static_web_demo = "${local.base}-demo-${local.suffix}"
    service_bus     = "${local.base}-sb-${local.suffix}"
    event_grid      = "${local.base}-events-${local.suffix}"
    quote_mock      = "${local.base}-qsmock-${local.suffix}"
    quote_mock_plan = "${local.base}-qsmock-plan"
    load_test       = "${local.base}-loadtest"
  }
}

resource "azurerm_resource_group" "poc" {
  name     = local.names.resource_group
  location = var.location
  tags     = local.tags
}
