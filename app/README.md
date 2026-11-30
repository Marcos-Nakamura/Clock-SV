# Servidor de Arquivos da Empresa — Aplicação

Servidor de arquivos compartilhado para um PC com Windows 11: pasta de rede acessível pela rede local (mesmo sem internet) e de fora pela VPN Tailscale, com contas individuais, histórico, lixeira com versões e painel de administração.

**Status: protótipo 1.** O núcleo (usuários, permissões, histórico, versões, lixeira) e o painel no navegador existem e têm testes automáticos. Ainda **não** fazem parte: o compartilhamento de rede do Windows, o acesso remoto (Tailscale), o encerramento seguro, o instalador e o programa cliente.

## O que o protótipo faz

- **Vigia a pasta compartilhada** a cada 5 segundos. Cada vez que um arquivo é salvo, guarda uma cópia (versão); quando um arquivo some, a última cópia vira um item da lixeira.
- **Histórico** de quem criou, alterou, renomeou ou apagou, com data e hora.
- **Lixeira e versões** por 30 dias; a cópia mais recente de cada arquivo nunca é eliminada. Só o administrador esvazia a lixeira.
- **Contas** com senha protegida (PBKDF2-SHA256), bloqueio por tentativas, bloqueio pelo administrador, permissões por pasta e acesso remoto por pessoa.
- **Painel no navegador** (somente neste PC) com as telas Estado, Usuários, Permissões, Histórico e Lixeira e versões.

### Limites conhecidos do protótipo

- **Quem fez cada ação:** o Windows só informa isso pela auditoria de arquivos, que entra numa etapa posterior. Por enquanto o histórico mostra "desconhecido" para criar, alterar e apagar. Por isso, nesta fase, só o administrador restaura itens da lixeira na prática.
- **As permissões por pasta ficam registradas**, mas ainda não são aplicadas nas pastas do Windows (NTFS).
- As cópias são feitas a cada salvamento (a pasta do Windows não permite interceptar uma exclusão), então o disco usado pelas versões é maior que o dos arquivos.

## Como rodar no Windows

1. **Instale o .NET SDK 8** (ou mais novo): https://dotnet.microsoft.com/download . Para conferir, abra o Terminal e digite `dotnet --version`.
2. Abra o Terminal **dentro da pasta `app`** (na pasta, clique com o botão direito → "Abrir no Terminal").
3. **Rode os testes** (devem aparecer todos aprovados e nenhum reprovado):

   ```
   dotnet run --project tests/Ensaios
   ```

4. **Ligue o servidor** com pastas de teste (crie-as antes; **não use arquivos da empresa**):

   ```
   dotnet run --project src/Server -- --pasta "C:\TesteServidor\Compartilhada" --dados "C:\TesteServidor\Dados"
   ```

5. Abra o navegador em **http://127.0.0.1:8480**. No primeiro acesso, crie a conta de administrador (senha com pelo menos 10 caracteres).
6. Para testar: coloque, altere e apague arquivos em `C:\TesteServidor\Compartilhada` e acompanhe nas telas **Histórico** e **Lixeira e versões**. Para encerrar o servidor, volte ao Terminal e aperte `Ctrl+C`.

A pasta de dados (`--dados`) precisa ficar **fora** da pasta compartilhada.

## Testes

- `dotnet run --project tests/Ensaios` roda todos os testes. Para rodar um grupo: `... -- F` (arquivos, versões, lixeira), `... -- A` (contas), `... -- E` (falhas), `... -- S` (segurança).
- Cada teste leva o ID do planejamento (A2, F7, E5…). Os testes usam um executor simples, sem pacotes externos; migram para xUnit quando o projeto passar a usar pacotes.
- `tests/smoke.sh` testa o painel de ponta a ponta (precisa de bash e Python; roda em Linux/macOS ou no Git Bash).
- Toda alteração deve rodar a suíte inteira antes de ser dada como pronta (regras completas no `CLAUDE.md`).

## Estrutura

```
src/Core      regras do sistema: contas, histórico, versões, lixeira, vigia (sem dependências externas)
src/Server    painel web e trabalho em segundo plano
tests/Ensaios testes automáticos (executor próprio)
tests/smoke.sh teste de ponta a ponta do painel
```
