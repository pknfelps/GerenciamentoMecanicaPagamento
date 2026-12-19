variable "environment" {
  description = "Ambiente do armazenamento de Pagamento."
  type        = string
  nullable    = false

  validation {
    condition     = contains(["hom", "prd"], var.environment)
    error_message = "O ambiente deve ser hom ou prd."
  }
}

locals {
  aws_region           = "us-east-1"
  table_prefix         = "mecanica-${var.environment}-pagamento"
  charge_history_index = "ChargesByOrder"
  outbox_work_index    = "OutboxWork"

  global_secondary_indexes = {
    Quotes = {
      QuoteDecisionWait = {
        hash_key   = "awaiting_partition"
        range_key  = "issued_at"
        projection = "KEYS_ONLY"
      }
    }
    Charges = {
      (local.charge_history_index) = {
        hash_key   = "order_id"
        range_key  = "created_at"
        projection = "ALL"
      }
    }
    IntegrationEvents = {
      (local.outbox_work_index) = {
        hash_key   = "outbox_partition"
        range_key  = "outbox_position"
        projection = "KEYS_ONLY"
      }
      NotificationWork = {
        hash_key   = "notification_partition"
        range_key  = "notification_due_at"
        projection = "KEYS_ONLY"
      }
    }
  }

  tables = {
    Quotes = {
      suffix     = "quotes"
      hash_key   = "order_id"
      range_key  = "version"
      attributes = { order_id = "S", version = "N", awaiting_partition = "S", issued_at = "S" }
    }
    Charges = {
      suffix     = "charges"
      hash_key   = "charge_id"
      range_key  = null
      attributes = { charge_id = "S", order_id = "S", created_at = "S" }
    }
    OrderChargeState = {
      suffix     = "order-charge-state"
      hash_key   = "order_id"
      range_key  = null
      attributes = { order_id = "S" }
    }
    Payments = {
      suffix     = "payments"
      hash_key   = "charge_id"
      range_key  = "provider_payment_id"
      attributes = { charge_id = "S", provider_payment_id = "S" }
    }
    IntegrationEvents = {
      suffix    = "integration-events"
      hash_key  = "event_key"
      range_key = null
      attributes = {
        event_key              = "S"
        outbox_partition       = "S"
        outbox_position        = "S"
        notification_partition = "S"
        notification_due_at    = "S"
      }
    }
  }
}

provider "aws" {
  region              = local.aws_region
  allowed_account_ids = ["121754142617"]

  default_tags {
    tags = {
      Project     = "mecanica"
      Environment = var.environment
      Component   = "pagamento"
      ManagedBy   = "Terraform"
    }
  }
}

resource "aws_dynamodb_table" "payment" {
  for_each     = local.tables
  name         = "${local.table_prefix}-${each.value.suffix}"
  billing_mode = "PAY_PER_REQUEST"
  hash_key     = each.value.hash_key
  range_key    = each.value.range_key

  dynamic "attribute" {
    for_each = each.value.attributes
    content {
      name = attribute.key
      type = attribute.value
    }
  }

  dynamic "global_secondary_index" {
    for_each = try(local.global_secondary_indexes[each.key], {})
    content {
      name            = global_secondary_index.key
      projection_type = global_secondary_index.value.projection

      key_schema {
        attribute_name = global_secondary_index.value.hash_key
        key_type       = "HASH"
      }

      key_schema {
        attribute_name = global_secondary_index.value.range_key
        key_type       = "RANGE"
      }
    }
  }
}

output "dynamodb_environment" {
  description = "Variáveis de ambiente de configuração DynamoDB para o workload de Pagamento."
  value = {
    DynamoDb__Region                 = local.aws_region
    DynamoDb__QuotesTable            = aws_dynamodb_table.payment["Quotes"].name
    DynamoDb__ChargesTable           = aws_dynamodb_table.payment["Charges"].name
    DynamoDb__OrderChargeStateTable  = aws_dynamodb_table.payment["OrderChargeState"].name
    DynamoDb__PaymentsTable          = aws_dynamodb_table.payment["Payments"].name
    DynamoDb__IntegrationEventsTable = aws_dynamodb_table.payment["IntegrationEvents"].name
    DynamoDb__ChargesByOrderIndex    = local.charge_history_index
  }
}
