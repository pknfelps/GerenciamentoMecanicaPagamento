mock_provider "aws" {
  override_during = plan
}

variables {
  environment = "hom"
}

run "waiting_versions_have_a_sparse_keys_only_index" {
  command = plan

  assert {
    condition = length(aws_dynamodb_table.payment) == 5 && aws_dynamodb_table.payment["Quotes"].billing_mode == "PAY_PER_REQUEST" && (
      one(aws_dynamodb_table.payment["Quotes"].global_secondary_index).name == "QuoteDecisionWait"
      && one(aws_dynamodb_table.payment["Quotes"].global_secondary_index).projection_type == "KEYS_ONLY"
      && toset([for part in one(aws_dynamodb_table.payment["Quotes"].global_secondary_index).key_schema : "${part.attribute_name}:${part.key_type}"])
      == toset(["awaiting_partition:HASH", "issued_at:RANGE"])
      && toset([for attribute in aws_dynamodb_table.payment["Quotes"].attribute : "${attribute.name}:${attribute.type}"])
      == toset(["order_id:S", "version:N", "awaiting_partition:S", "issued_at:S"])
    )
    error_message = "A tabela de versões deve expor somente o índice esparso de espera, com chaves técnicas e sem valores de proposta projetados."
  }
}

run "production_wait_index_remains_owned_by_production" {
  command = plan
  variables { environment = "prd" }

  assert {
    condition = aws_dynamodb_table.payment["Quotes"].name == "mecanica-prd-pagamento-quotes" && (
      one(aws_dynamodb_table.payment["Quotes"].global_secondary_index).name == "QuoteDecisionWait"
      && one(aws_dynamodb_table.payment["Quotes"].global_secondary_index).projection_type == "KEYS_ONLY"
    )
    error_message = "Prd deve usar sua própria tabela e o mesmo contrato técnico de índice."
  }
}
