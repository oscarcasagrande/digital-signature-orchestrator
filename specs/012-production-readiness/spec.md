# Feature Specification: Prontidão para produção

**Feature Branch**: `feat/012-production-readiness`

**Created**: 2026-12-28

**Status**: Implemented

**Input**: Revisão completa do código, seguida de cinco etapas: correções imediatas, segurança de configuração, adapters conforme os contratos publicados, escala e lacunas de produto.

## Clarifications

- Q: Por onde sai o código de confirmação? → A: E-mail por SMTP. SMS e WhatsApp são recusados na criação quando não há serviço configurado.
- Q: Como a identidade condiciona a assinatura? → A: Cada signatário pode informar `proofingSessionId`; o documento só vai para assinatura com todas as sessões APPROVED, e uma REJECTED rejeita o processo. Sem o campo, nada muda.
- Q: Qual o prazo de assinatura? → A: 30 dias, configurável, e cada processo pode informar o seu.

## Requirements

- **FR-001**: Um cliente nunca lê nem altera sessões, callbacks ou processos de outro.
- **FR-002**: Mensagem ilegível vai para a DLQ sem bloquear a fila.
- **FR-003**: Fora de Development, API e Worker não iniciam com configuração insegura, e a mensagem não mostra valores.
- **FR-004**: Busca de documentos e callbacks não alcançam redes internas por padrão.
- **FR-005**: Os adapters DocuSign e Lacuna seguem os contratos publicados, inclusive webhooks, expiração e limites de consulta.
- **FR-006**: Processos diferentes avançam em paralelo; o mesmo processo, em ordem.
- **FR-007**: Há no máximo uma operação de consulta por processo, com espera crescente.
- **FR-008**: O cancelamento no provider é repetido até concluir.
- **FR-009**: Tabelas técnicas têm limpeza; journal, operações e artefatos nunca são apagados.
- **FR-010**: O código sai por SMTP e não aparece em logs; canal sem serviço é recusado na criação.
- **FR-011**: Processo não assinado até o prazo expira, é cancelado no provider e notificado; se já estava assinado no provider, conclui.
- **FR-012**: Com `proofingSessionId`, nada vai ao provider antes da aprovação da identidade.

## Fora de escopo

SMS e WhatsApp reais, fornecedor real de identidade, validação contra os sandboxes (exige credenciais), purga das DLQs do RabbitMQ.
