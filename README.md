# Continuação do trabalho no fork

Material de apoio: contexto do que foi feito, rascunhos da issue e das PRs, e imagens. **Este branch não tem código do app e não deve ir para o `main`.** Não apague o branch enquanto houver issue ou PR usando as imagens.

| Arquivo | Conteúdo |
|---|---|
| `ISSUE.md` | Issue para o projeto original (enviar primeiro) |
| `PR-1-wayland.md` | Primeira PR, quase pronta |
| `PR-OUTLINES.md` | Resumo das próximas PRs |
| `images/` | Capturas. As que têm `sample-data` no nome usam números de exemplo |

## Situação em 26/12/2026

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

1. **Notebook:** `git clone https://github.com/AlexandreGLopes/Shaderless.git`, depois `./run-gui.sh`. Precisa do .NET 10 SDK, da Steam e do `libwebkit2gtk-4.1-0`. Anotar a placa, o driver, o sistema e a linha `Window backend` do terminal.
   - Com NVIDIA: conferir se nada mudou no caminho original do cache e se a janela trava ao minimizar.
   - Com AMD ou Intel: `Recorded Only`, ler a comparação e testar `Add to Game` e `Undo` se houver algo novo.
2. Completar a linha `[laptop]` do `ISSUE.md` e abrir a issue no projeto original.
3. Conforme a resposta, criar um branch por PR a partir do `main` do autor (remoto `upstream`), só com aquela parte.
   - PR 1: o commit `5a5b44a` também tem a porcentagem e o terminal silencioso; levar só a parte da janela.
   - Não levar o commit `7f10253`, que aponta os endereços para o fork.

**Ainda não verificado:** jogar online depois de uma sessão offline; tooltip do `Replace` desabilitado na janela real; Podman; NVIDIA e Intel.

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
