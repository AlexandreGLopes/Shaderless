# Continuação do trabalho no fork

Material de apoio: contexto do que foi feito, rascunhos da issue e das PRs, e imagens. **Este branch não tem código do app e não deve ir para o `main`.** Não apague o branch enquanto houver issue ou PR usando as imagens.

| Arquivo | Conteúdo |
|---|---|
| `ISSUE.md` | Issue para o projeto original (enviar primeiro) |
| `PR-1-wayland.md` | Primeira PR, quase pronta |
| `PR-OUTLINES.md` | Resumo das próximas PRs |
| `images/` | Capturas. As que têm `sample-data` no nome usam números de exemplo |

## Máquinas de teste

| | Desktop | Notebook |
|---|---|---|
| Modelo | PC montado, placa-mãe ASRock A520M-HVS | Acer Nitro ANV15-51 |
| CPU | AMD Ryzen 5 5500X3D (12 threads) | Intel Core i7-13620H (16 threads) |
| RAM | 32 GB | 32 GB |
| GPU | AMD Radeon RX 9060 XT 16 GB (PowerColor, RADV GFX1200) | NVIDIA GeForce RTX 4050 Laptop + Intel UHD (híbrido, PRIME offload) |
| Driver | Mesa 25.2.8 (RADV) | NVIDIA 595.112.07; Intel com Mesa 25.2.8 |
| Sistema | Zorin OS 18.2, GNOME 46 Wayland, kernel 7.0.0 | Zorin OS 18.2, GNOME 46 Wayland, kernel 7.0.0 |
| WebKitGTK | 2.52.6 | 2.52.6 |
| Steam / Proton | Steam nativa, Proton 11.0 (LOTF) e GE-Proton10-34 (Nightreign) | Steam nativa, GE-Proton10-34 |
| `Window backend` | `wayland,x11` | `x11 (NVIDIA GPU)` |

## Situação em 27/12/2026 (notebook)

O `main` do fork recebeu mais 7 commits, feitos e testados no notebook com NVIDIA (código, spec e registros de teste).

**Feito**
1. **`run-gui.sh` compila o app e a CLI juntos**, em Release. Antes, quem rodava só a GUI a partir do código não tinha a CLI, e o Offline Record falhava com `shaderless-cli wasn't found`.
2. **Cache separado na NVIDIA** (seção 6.8 da spec), com o mesmo contrato da Mesa: compilar em `compiled/<appid>/`, comparar, `Add to Game`, `Replace` e `Undo`. Em todo fluxo NVIDIA, um reset do cache move os arquivos para backup em vez de apagar.
3. **Elden Ring (1245620)** no catálogo do Offline Record.
4. **Offline Record em jogos com EAC não testados** (seção 5.10 da spec; commits `f99f67d` com a spec, `8f7eb3c` com o código e `7a865b9` com a correção). Fica atrás da opção `Allow Offline Record on untested EasyAntiCheat games`, desligada por padrão.
   - O executável vem do campo `executable` do `EasyAntiCheat/settings.json`, e o iniciador, do comando da Steam.
   - Backup de `AppData`, `Documents` e `Saved Games`, com limite de 2 GiB.
   - A limpeza usa o que ficou gravado na sessão, então funciona mesmo com a opção desligada no meio.
   - O catálogo continua sendo a lista dos testados.
   - **Bug achado na revisão:** em Debian e Ubuntu, `~/.steam/steam` é um link para `~/.steam/debian-installation`. O scan e a Steam usavam caminhos diferentes, e o iniciador nunca era encontrado. Corrigido no `7a865b9`, com teste.

**Medido no notebook**
- **Problema encontrado:** na NVIDIA, a primeira compilação de um jogo apaga o cache montado pelo jogo, sem backup. No Nightreign, 311,8 MB viraram 42,78 MB (imagem 08). O código é da v0.3.0: sem `shaderless_runtime.stamp`, o runtime conta como mudado.
- **Fase 0:** as chaves compiladas coincidem com as do jogo (5.007 de 5.008) e o cabeçalho é igual. O driver lê uma `shaderless_partN` com dicionário zstd diferente: com só o compilado como `part1`, o jogo gravou 28 entradas em vez de 5.035.
- **Teste manual no app (Nightreign):** `Recorded Only` deixou o cache do jogo idêntico por hash. A comparação deu `1 new, 5,007 already, 28 only in the game's`. `Add to Game` criou a `part1`, que o processo do jogo recebeu e abriu. `Undo` com o jogo aberto foi recusado, e depois de fechar devolveu hashes idênticos.
- **Elden Ring:** sessão offline sem processo do EAC, 2.754 pipelines em cerca de 1 min, pasta limpa segundos depois. Compilado: 232 novos e 2.660 já no cache do jogo (imagem 09).

**Testes automáticos:** 335 passam e 2 falham (as mesmas duas).

**Não testado ainda:** Offline Record num jogo com EAC fora do catálogo (nenhum instalado no notebook); LOTF na NVIDIA com volume grande; Proton sem o hook; Flatpak, Heroic e Lutris na NVIDIA (só ganharam o backup).

## Situação em 26/12/2026 (desktop)

O `main` do fork tem tudo, com 6 commits sobre a v0.3.0-beta do autor. Testado num PC com AMD (RADV GFX1200, Mesa 25.2.8, Zorin OS, GNOME Wayland).

**Feito**
1. **Offline Record** para Lords of the Fallen (1501750) e Nightreign (2622380): grava sem EasyAntiCheat e limpa a pasta ao fechar o jogo.
2. **Nightreign lido no Linux:** nomes de arquivos sem diferenciar maiúsculas e Oodle nativa.
3. **Cache em AMD:** pasta separada, biblioteca certa da Steam, comparar, adicionar, substituir e desfazer.
4. **Stop**, confirmação de compilações enormes, tooltips e porcentagem que só sobe.
5. **Janela travada ao minimizar:** Wayland quando não há NVIDIA.
6. `build-native.sh --container`, para recompilar o gravador em sistemas com mingw antigo.

**Medido:** nos dois jogos, o `Recorded Only` não trouxe shader novo, porque o cache da Steam já tinha todos. O `Re-Compile` do Nightreign gera cerca de 2 milhões de combinações quase todas inúteis. Travadas dentro do jogo não foram medidas.

**Testes automáticos:** 266 passam, 1 é ignorado e 2 falham (`Test_GameDiscovery_HeroicSource` e `Test_GameManager_StrictPhysicalDiskTruth`), falhas já conhecidas.

A especificação completa, com as decisões, está em `docs/offline-eac-session.md`, no `main`.

## Próximos passos

1. **Notebook:** concluído em 27/12/2026 (ver acima). Faltam o LOTF com volume grande e o teste de minimizar a janela durante uma compilação na NVIDIA.
2. Abrir a issue (`ISSUE.md`) no projeto original. As especificações das duas máquinas já estão preenchidas.
3. Conforme a resposta, criar um branch por PR a partir do `main` do autor (remoto `upstream`), só com aquela parte.
   - PR 1: o commit `5a5b44a` também tem a porcentagem e o terminal silencioso; levar só a parte da janela.
   - Não levar o commit `7f10253`, que aponta os endereços para o fork.
   - PR 4 (NVIDIA): commits `2704197` e `643fd99`. Depende da PR 3, exceto o `2704197`, que pode ir sozinho.
   - PR 8 (trava do scan ao abrir): commit `fc7259c` e o ajuste de comentário que veio depois. Pequena e independente das outras.
   - O `575907c` (`run-gui.sh` com a CLI) só importa junto com o Offline Record, que é o único que usa a CLI.
   - PR 6 (Offline Record): primeiro só o catálogo. O modo para jogos não testados (`8f7eb3c` e `7a865b9`) vai numa PR à parte, só se o autor aceitar a primeira.

**Ainda não verificado:** jogar online depois de uma sessão offline; tooltip do `Replace` desabilitado na janela real; Podman; Intel sozinha.

**Gravações:** os arquivos `~/.local/share/shaderless/games/<appid>/recording.db` devem servir em outro computador com a mesma versão do jogo. O cache compilado não serve. Não publicar gravações, saves nem a Oodle.

## Regras de trabalho

- Uma sessão nova do Claude deve ler este arquivo e a especificação antes de começar.
- Opus: arquitetura, especificação e revisão. Sonnet: implementação do que já está especificado.
- Commits sem linha `Co-Authored-By` e sem aspas duplas na mensagem.
- Commit, envio, issue e PR só com autorização.
- Nenhum arquivo do Shaderless pode estar na pasta do jogo quando ele abre com EasyAntiCheat. Não ampliar o Offline Record para outros jogos sem testar.
- Usar no Git o e-mail `noreply` do GitHub neste projeto.

## Instalar a própria versão no menu do sistema

Na raiz do projeto:

```bash
D=~/.local/opt/shaderless
for p in App Cli; do dotnet publish src/Shaderless.$p -c Release -r linux-x64 --self-contained true -o "$D/bin"; done
cp -r assets run-gui.sh run-cli.sh install-desktop.sh README.md LICENSE LICENSE-EXCEPTION.txt THIRD-PARTY-NOTICES.md "$D/"
"$D/install-desktop.sh"
```

O ícone abre essa cópia. Para atualizar, feche o app e repita os comandos.
