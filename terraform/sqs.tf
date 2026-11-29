locals {
  sqs_inbox_name = "mecanica-${var.environment}-pagamento-inbox"
}

resource "aws_sqs_queue" "integration_dlq" {
  name                      = "${local.sqs_inbox_name}-dlq"
  fifo_queue                = false
  message_retention_seconds = 1209600
  sqs_managed_sse_enabled   = true
}

resource "aws_sqs_queue" "integration_inbox" {
  name                       = local.sqs_inbox_name
  fifo_queue                 = false
  message_retention_seconds  = 345600
  visibility_timeout_seconds = 60
  receive_wait_time_seconds  = 20
  sqs_managed_sse_enabled    = true

  redrive_policy = jsonencode({
    deadLetterTargetArn = aws_sqs_queue.integration_dlq.arn
    maxReceiveCount     = 5
  })
}

resource "aws_sqs_queue_redrive_allow_policy" "integration_dlq" {
  queue_url = aws_sqs_queue.integration_dlq.url

  redrive_allow_policy = jsonencode({
    redrivePermission = "byQueue"
    sourceQueueArns   = [aws_sqs_queue.integration_inbox.arn]
  })
}

output "sqs_inbox" {
  description = "Fila de entrada e DLQ do serviço."
  value = {
    name     = aws_sqs_queue.integration_inbox.name
    url      = aws_sqs_queue.integration_inbox.url
    arn      = aws_sqs_queue.integration_inbox.arn
    dlq_name = aws_sqs_queue.integration_dlq.name
    dlq_url  = aws_sqs_queue.integration_dlq.url
    dlq_arn  = aws_sqs_queue.integration_dlq.arn
  }
}
