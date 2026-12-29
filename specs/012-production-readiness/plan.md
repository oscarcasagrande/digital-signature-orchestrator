# Implementation Plan: Prontidão para produção

**Spec**: [spec.md](spec.md) · **Decisões**: D-095 a D-106 em [DECISIONS.md](../../docs/DECISIONS.md)

- **Configuração segura**: `ProductionSafety` no início de API e Worker.
- **Escala**: `OperationConsumer` com `Prefetch` mensagens em paralelo, encadeadas por processo; `PollState` no `input_json` da operação; `DataRetentionService`.
- **Cancelamento**: `ProviderCancellation` cria `PROVIDER_CANCEL`, que roda após o fim do processo.
- **Envio**: `ChannelNotifier` escolhe SMTP (MailKit) ou simulação; `NotificationChannels` diz ao `CreateProcessHandler` o que existe.
- **Prazo**: coluna `signature_process.expires_at`; `ExpirationWorker` chama `ExpirationService`, que reconcilia antes de expirar.
- **Identidade**: coluna `signer.proofing_session_id`; a verificação fica no início de `PROVIDER_CREATE_PROCESS`, que se reagenda enquanto espera e é acordada por `IdentityValidationRunner`.
- **Migrações**: `AddRetentionIndexes`, `AddDeadlineAndSignerProofing` (só acrescentam índices e colunas opcionais).
