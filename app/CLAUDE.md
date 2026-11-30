# CLAUDE.md (repositório da aplicação)

Versão resumida das instruções do projeto, para quem abrir só este repositório. A versão completa fica na pasta acima (`../CLAUDE.md`), fora do Git.

**Projeto:** servidor de arquivos para uma empresa (até 10 usuários), PC Windows 11, pasta de rede acessível na rede local e pela VPN Tailscale. Tudo em C#/.NET. Fase atual: protótipo 1 (núcleo + painel no navegador); veja o `README.md`.

**Comunicação:** o responsável não programa. Responda em português, em linguagem simples. Código em inglês; mensagens de commit e textos para o usuário final em português.

**Testes (obrigatório em toda alteração):**
1. Rode a suíte completa antes de dar qualquer coisa como pronta; nunca diga "pronto" sem ver os testes passando.
2. Funcionalidade nova entra com testes novos (funcionamento e falhas).
3. Todo bug corrigido ganha antes um teste que o reproduz.
4. Regra de negócio alterada, teste alterado, na mesma alteração.
5. Nunca enfraquecer, ignorar ou apagar um teste sem aprovação explícita do responsável.
6. Mudança em encerramento, recuperação, lixeira, versões, permissões ou acesso remoto exige também os testes de nível 2 (máquina virtual) antes de ir ao servidor real.

**Segurança:** nunca usar dados reais da empresa; nunca guardar senhas em texto puro; nunca versionar segredos; nunca abrir portas no roteador; operações destrutivas só com confirmação. O painel só atende em 127.0.0.1.

**Git:** commit e push só quando o responsável pedir.

**Comandos** (a partir desta pasta):
- Compilar: `dotnet build ServidorClock.sln`
- Testes automáticos: `dotnet run --project tests/Ensaios` (aceita um prefixo de ID, ex.: `-- F`)
- Teste do painel: `tests/smoke.sh <url> <pasta compartilhada>` (servidor já rodando)
- Ligar o servidor: `dotnet run --project src/Server -- --pasta <pasta> --dados <pasta fora da anterior>`

**Mapa do código:** `src/Core` (regras; sem pacotes externos) → `src/Server` (painel e vigia) → `tests/Ensaios`. Operações de arquivo que não podem deixar nada pela metade usam o padrão "grava num temporário e troca de uma vez" (`Atomic`, `AtomicFileCopier`).
