# Sessão offline sem EasyAntiCheat e correções do Nightreign

Base: `v0.3.0-beta` (`fe4c35f`). Alvos: Lords of the Fallen (1501750) e Elden Ring Nightreign (2622380), Steam nativa, AMD/RADV.

## 1. Objetivo

1. Fazer o Nightreign ser lido corretamente a partir dos arquivos do jogo.
2. Permitir gravar pipelines em jogos com EAC numa sessão offline, em que o EAC não é iniciado, e restaurar a pasta depois.

**Regra central:** nenhum arquivo do Shaderless pode estar na pasta do jogo quando ele é aberto com o EAC. O recurso não esconde nada do anti-cheat, não altera arquivos do EAC e não roda junto com ele.

Fora do escopo: Flatpak, Heroic, Lutris, BattlEye e outros anti-cheats, jogos fora do catálogo (para jogos com EasyAntiCheat, ver 5.10), edição automática do `localconfig.vdf`.

## 2. Fatos verificados

| Fato | Origem |
|---|---|
| Os dois jogos abrem e carregam o save sem o EAC quando o executável é trocado nas opções da Steam. `steam_appid.txt` não é necessário | Teste manual em 25/12/2026 |
| O motor **já detecta** o EAC no Nightreign. O botão Record aparece porque a UI só o bloqueia quando `needsRecordFirst` é verdadeiro e o texto da nota contém `blocks ● record`. `RecorderManager.Install` recusaria | Execução de `DetectAntiCheat` na pasta real; `UiAssets.cs` |
| O leitor procura `Data0.bhd`, mas no disco é `data0.bhd`. Com links de nome correto, `Detect` passa a retornar `DXIL+RTS0` | Execução de `FromSoftReader` |
| Corrigido o nome, `Index` falha com `Failed to decompress Oodle data (Expected: 630545, Result: 0)`. `Codecs.Load` retorna sem fazer nada fora do Windows | Idem; `Codecs.cs` |
| O LOTF é detectado como Unreal 5.1 e exige gravação | `scan-readiness.json` |
| `recorder.cpp` recusa gravar se houver `EasyAntiCheat` ou `start_protected_game.exe` ao lado do exe. Isso afeta o Nightreign; no LOTF o EAC fica na raiz | `admitted()` |
| `ShaderEngine.Offline.cs` usa `kernel32`, registro e processo suspenso. Serve de referência, não é reutilizável no Linux | Leitura |
| Testes na base: 99 passam, 1 ignorado, 2 falham por esperarem outra biblioteca de jogos (`Test_GameDiscovery_HeroicSource`, `Test_GameManager_StrictPhysicalDiskTruth`) | `dotnet test` |

**Detecção do LOTF:** com a fase 1 aplicada e o id `1501750`, `Detect` retorna Unreal 5.1 e `Index` lê 89.845 shaders em 7 s, igual ao app. A causa da classificação `Carved` numa sonda anterior não foi isolada (id diferente e Oodle nativo ausente).

## 3. Fase 1: leitura do Nightreign

### 3.1 Nomes sem diferenciar maiúsculas
Em `upstream/Shaderless.Engine/FromSoft/FromSoftReader.cs`:
- `SourceFiles` deve listar a pasta e comparar com `OrdinalIgnoreCase`, mantendo a ordem de `Title.Archives`.
- Localizar o `.bdt` da mesma forma, num auxiliar único usado também em `ShaderFilesOf` e no ramo de título desconhecido de `Detect`.
- Aplicar o mesmo à pasta `shader` (Dark Souls: Remastered).
- Se houver dois nomes que só diferem em maiúsculas, preferir o exato.

Em `ShaderCompilerCoordinator.GetOrComputeStaticReadiness`, trocar o sufixo da chave de `v3` para `v4`. Sem isso o erro antigo continua em cache.

### 3.2 Oodle no Linux
Em `upstream/Shaderless.Engine/App/Codecs.cs`:
- Carregar o Oodle nativo também no Linux x64 com AVX2 e BMI2. O CUE4Parse já conhece `liboodle-data-shared.so` (release OodleUE `2026-06-04-1357`, pacote `gcc-x64`).
- Incluir o SHA-256 dessa biblioteca em `Pinned`. Nunca carregar arquivo sem hash conferido.
- Baixar sob demanda. Não incluir no pacote, pois o Oodle não é redistribuível.
- Manter o comportamento de `zlib` inalterado.
- Se o download falhar, a mensagem deve citar o Oodle, e não "arquivo não suportado".
- Confirmar que `AppStore.DefaultDir` aponta para um local gravável no Linux.

**Resultado (26/12/2026):** 3.1 e 3.2 implementados e revisados, sem commit. No Nightreign real, `Index` lê 56.410 shaders, mas `Planner.Check` retorna `NeedsRecording`: quase nenhum vertex shader tem layout conhecido, e o plano máximo seria de 1,9 milhão de pipelines, na maioria adivinhados. **A sessão offline continua necessária para esse jogo.**

### 3.3 Falha ao obter o Oodle (concluída em 26/12/2026)
- No Linux, os leitores Unreal voltam ao decodificador em C# (comportamento anterior) quando o Oodle nativo não puder ser obtido. No FromSoftware o erro é mantido, pois o decodificador em C# falha nesses arquivos.
- No Windows nada muda.
- Tentar o download no máximo uma vez a cada 5 minutos por processo, para um scan sem internet não ficar lento.
- `GetOrComputeStaticReadiness` não grava em `scan-readiness.json` um resultado causado por falha de download. Usar um tipo de exceção próprio, sem comparar texto. Isso inclui o resultado Unreal obtido pelo decodificador em C#: ele é recalculado a cada scan até o Oodle ficar disponível.

**Aceite:** teste com download que falha: Unreal usa o decodificador em C#, FromSoftware mostra o erro, nada vai para o cache, e uma nova tentativa bem-sucedida recupera o jogo.

## 4. Fase 2: UI do anti-cheat (concluída em 26/12/2026)

- Acrescentar `string? AntiCheat` a `GameInfo`, preenchido no scan com o valor de `StaticReadinessEntry` ou `DetectAntiCheat`. Preencher também em `RefreshSingleGameRecorderState`.
- Em `UiAssets.cs`, bloquear o Record por `g.antiCheat`, não pelo texto da nota. Vale para os dois ramos de botões.
- `Install` e `TryAutoInstall` continuam recusando anti-cheat, sem exceção.

**Aceite:** o Nightreign mostra Needs Recording com Record bloqueado. Um jogo com EAC que compile a partir dos arquivos mostra Record bloqueado e mantém Kill Stutter.

## 5. Fase 3: sessão offline

### 5.1 Fluxo

```
App: "Offline Record" + confirmação
 └─ grava um PEDIDO na pasta de dados (nada na pasta do jogo)
 └─ abre steam://rungameid/<appid>
Steam: executa  <wrapper> %command%
 └─ wrapper encontra o pedido e chama  shaderless-cli offline-prepare <appid>
      └─ valida, copia o save, grava o diário, instala o gravador
 └─ troca o iniciador do EAC pelo exe do jogo e espera ele fechar
 └─ chama  shaderless-cli offline-cleanup <appid>
```

Só o wrapper instala o gravador. Se ele não estiver configurado na Steam, o jogo abre normalmente com o EAC e com a pasta intacta, e o pedido expira.

### 5.2 Catálogo
`src/Shaderless.Core/Games/OfflineEacCatalog.cs`, lista fixa no código:

| AppId | Iniciador (EAC) | Executável | Saves, a partir de `pfx/drive_c/users/steamuser` |
|---|---|---|---|
| 1501750 | `LOTF2.exe` | `LOTF2/Binaries/Win64/LOTF2-Win64-Shipping.exe` | `AppData/Local/LOTF2/Saved/SaveGames` |
| 2622380 | `Game/start_protected_game.exe` | `Game/nightreign.exe` | `AppData/Roaming/Nightreign` |
| 1245620 | `Game/start_protected_game.exe` | `Game/eldenring.exe` | `AppData/Roaming/EldenRing` |

**Elden Ring (27/12/2026).** Mesma estrutura do Nightreign, conferida na instalação do notebook (build 25827938): iniciador e executável em `Game/`, EAC em `Game/EasyAntiCheat`, saves em `AppData/Roaming/EldenRing/<steamid>`. O leitor FromSoftware já reconhece `eldenring.exe` (`Data0`–`Data3` e `DLC`). Teste manual em 27/12/2026, no notebook (NVIDIA, GE-Proton10-34): pelo wrapper, o jogo abriu direto em `eldenring.exe`, sem processo do EAC. O save foi copiado antes, e cerca de 1 min de jogo gravou 2.754 pipelines. A pasta `Game/` ficou sem arquivos do Shaderless segundos depois de fechar.

Só entram jogos testados no Linux. Não usar o `offline-eac.json` do upstream.

### 5.3 Estado
Em `<DataDir>/offline/<appid>/`:
- `request.json`: `appId`, `gameId`, `installPath`, `prefixPath`, caminho da CLI, `createdAt`. Vale 120 s.
- `session.json` (diário): `state` (`Preparing`, `Running`, `Cleaning`), `nonce` de 128 bits, `installPath`, `exeDir`, `buildId`, `original[]` (caminho, tamanho, mtime de toda a instalação), `created[]` (nomes) e `hashes{}`.
- `lock`: exclusão entre app, CLI e wrapper.

Gravações atômicas com flush em disco. O diário registra cada nome **antes** de o arquivo ser criado, incluindo temporários. Diário ilegível conta como sessão pendente: bloqueia, nunca é ignorado.

### 5.4 Wrapper
O app instala `<DataDir>/bin/steam-launch.sh` (0755) e o atualiza ao iniciar. Opção que o usuário cola na Steam, mantendo o que já usa:

```
MANGOHUD=1 gamemoderun "<DataDir>/bin/steam-launch.sh" %command%
```

Comportamento, com o AppId extraído do argumento `AppId=<n>`:

| Situação | Ação |
|---|---|
| Sem pedido e sem diário | `exec "$@"`, sem iniciar .NET |
| Diário pendente | Rodar cleanup. Se limpar, seguir para as linhas abaixo; se não, avisar (`notify-send`) e sair com erro **sem abrir o jogo** |
| Pedido expirado | Apagar o pedido e abrir normalmente |
| Pedido válido | Consumir por `mv` e rodar `offline-prepare`. Se falhar, rodar cleanup e sair sem abrir |
| Preparado | Trocar o argumento **igual** ao caminho do iniciador pelo exe. Zero ou mais de uma troca: cleanup e erro |
| CLI ausente com diário pendente | Não abrir o jogo |
| `wrapper.lock` ocupado | Avisar e sair sem abrir |

Ao abrir a sessão, exportar `SHADERLESS_OFFLINE_SESSION=<nonce>` e pôr `d3d12=n,b` em `WINEDLLOVERRIDES`, preservando o valor existente. Rodar como filho (não `exec`), tratar `TERM`/`INT`/`HUP`, fazer a limpeza e devolver o código de saída do jogo. Ler os arquivos de estado como dados, nunca com `source` ou `eval`.

### 5.5 `offline-prepare`
Despachar antes de `DriverDetector` em `Cli/Program.cs`, para não atrasar a abertura. Recusar se:
- o jogo não estiver no catálogo ou não for Steam nativa;
- `DetectAntiCheat` não for `EasyAntiCheat`, ou a chamada com `ignore: EasyAntiCheat` achar outro;
- o jogo estiver em execução ou sendo compilado;
- já existir na pasta do exe qualquer nome que a sessão criaria, `d3d12.dll`/`dxgi.dll` de terceiros ou ReShade;
- a cópia do save falhar. Destino: `<DataDir>/games/<id>/save-backups/<data>`, mantendo as 5 últimas. Pasta de saves inexistente não é erro.

Instalar `d3d12.dll`, `shaderless.ini`, `shaderless.armed` e, se `NeedsStreamlineCompanion`, `dxgi.dll`. Extrair a parte comum de `RecorderManager.Install` para um método interno; não apagar `goverlay.vars` nem migrar arquivos legados aqui.

### 5.6 Gravador nativo
Em `recorder.cpp`, `admitted()` passa a aceitar um segundo modo:

```ini
[shaderless]
armed=offline-eac
session=<nonce>
```

- Exigir `SHADERLESS_OFFLINE_SESSION` igual a `session`. Diferente ou ausente: não gravar.
- Ignorar **apenas** `EasyAntiCheat`, `EasyAntiCheat_EOS` e `start_protected_game.exe` na checagem ao lado do exe.
- Manter as demais marcas e a recusa quando a DLL cliente do EAC/BattlEye estiver carregada.
- `armed=1` continua idêntico.

Recompilar com `build-native.sh` e versionar os binários.

### 5.7 `offline-cleanup`
Idempotente e seguro para repetir.
1. Obter o lock. Se o jogo estiver ativo, não mexer.
2. Esperar até 30 s o Wine liberar os arquivos.
3. Apagar primeiro o que é carregado: `d3d12.dll`, `dxgi.dll`, `shaderless.armed`, `shaderless.ini`.
4. Importar `shaderless.db` para `recording.db`. Se falhar, mover o banco para `<DataDir>/games/<id>/offline-session/`; a pasta do jogo fica limpa mesmo assim.
5. Mover `shaderless.log` para a mesma pasta e apagar o restante do diário.
6. Comparar com `original[]`.
7. Remover o diário só quando nenhum nome de `created[]` existir.

Apagar somente nomes do diário, e DLLs somente se `IsOurProxy` ou o hash confirmarem.

**Jogo ativo:** não usar `ProtonRunner.IsGameRunning`. Ele examina todos os argumentos de todos os processos, e o próprio wrapper carrega `start_protected_game.exe` na linha de comando. Comparar só o nome em `argv[0]` e verificar se `d3d12.dll` está mapeada (`IsFileMappedByExternalProcess`).

**Comparação:** arquivo novo ou alterado `.dll`, `.exe`, `.asi` ou `.sys` mantém o jogo bloqueado e é listado, exceto se o `buildid` mudou (atualização da Steam). Outros arquivos são só informados: o LOTF sempre altera `.sentry-native`, e o vkd3d escreve `vkd3d-proton.cache*`.

### 5.8 Integração
- Ao iniciar e em cada scan, o app tenta limpar sessões pendentes.
- Com pedido ou diário presente: Play, Record e Compile bloqueados para o jogo; `Import`, `Uninstall` e `MigrateLegacyFiles` não tocam na pasta.
- UI: botão **Offline Record** só para jogos do catálogo, no lugar do Record bloqueado. O modal explica o risco, pede a Steam em modo offline, mostra a opção de inicialização com botão de copiar e exige confirmação a cada sessão.
- Se o pedido expirar sem ser consumido, avisar que o wrapper não está configurado.
- CLI: `offline-record <jogo>`, `offline-status`, `offline-cleanup <appid>`.
- Textos "blocks ● Record" passam a indicar Offline Record quando o jogo estiver no catálogo.

### 5.9 Decisões após a parte 1 (26/12/2026)

A parte 1 (catálogo, estado, limpeza, bloqueios e CLI `offline-status`/`offline-cleanup`) está concluída e revisada, sem commit. Para a parte 2:

**Pedido sem diário.** Um pedido válido bloqueia Play, Record e Compile no app, para não haver duas aberturas. `Import` e as demais rotinas seguem normais, pois nada foi instalado. Pedido expirado não bloqueia.

**Wrapper vivo.** Entre a preparação e o aparecimento do jogo em `/proc`, um scan do app não pode limpar a sessão:
- o wrapper mantém `flock` exclusivo em `<DataDir>/offline/<appid>/wrapper.lock` desde antes de `offline-prepare` até sair, e o descritor é herdado pelo jogo;
- a limpeza trata esse lock ocupado como jogo ativo;
- só `offline-cleanup <appid> --from-wrapper` ignora esse lock. As demais verificações de jogo ativo continuam valendo;
- sem o utilitário `flock`, o wrapper não abre a sessão offline e segue a regra de falha da tabela 5.4.

**Sessão presa.** Novo comando `offline-recover <appid>`, sempre explícito: mostra o que encontrou e só age com `--yes`. Exige jogo inativo e nunca roda sozinho.
- *Pasta íntegra, mas com programas alterados:* aceita o estado atual e encerra a sessão, só se nenhum nome de `created[]` restar. DLL de terceiro pode ficar se a pessoa confirmar, desde que `IsOurProxy` seja falso.
- *Jogo desinstalado:* encerra só se `steamapps` estiver acessível, o `appmanifest` não existir e a pasta também não. Disco ausente não conta.
- *Diário corrompido:* localiza a instalação pelo scan da Steam e o catálogo, remove apenas os nomes fixos `shaderless.*` e `shaderless_creates.csv`, temporários no formato `<nome>.<32 hex>.tmp` e as DLLs em que `IsOurProxy` for verdadeiro. A gravação é importada ou guardada como em 5.7. O diário corrompido é movido para `offline-session/`, não apagado.

**Aviso na UI.** Sessão pendente que não pôde ser limpa mostra uma faixa fixa no app, com o motivo, o comando a usar e o texto: não abra o jogo nem remova o script das opções da Steam até resolver.

### 5.10 Jogos com EAC fora do catálogo (não testados)

Decidido com o usuário em 27/12/2026. Substitui, para jogos com EasyAntiCheat, o "jogos fora do catálogo" da seção 1. BattlEye e outros anti-cheats continuam fora.

**Objetivo.** Permitir `Offline Record` em qualquer jogo da Steam nativa com EasyAntiCheat cuja configuração indique o executável real. O recurso fica atrás de uma opção desligada por padrão. O catálogo de 5.2 continua sendo a lista de jogos **testados**.

**Fato verificado (27/12/2026).** `EasyAntiCheat/settings.json` tem o campo `executable`, relativo à pasta que contém `EasyAntiCheat`. Nos três jogos do catálogo, resolvido assim, ele leva exatamente ao executável da tabela 5.2. O campo traz `eldenring.exe` e `nightreign.exe`, relativos a `Game/` (no Nightreign a pasta é `easyanticheat`, em minúsculas). No LOTF traz `LOTF2\Binaries\Win64\LOTF2-Win64-Shipping.exe`, com `\` e relativo à raiz da instalação. O arquivo começa com BOM.

**Riscos que justificam o modelo.** (1) Um jogo desconhecido pode abrir e conectar sem o EAC: kick ou ban. (2) O save pode mudar sem que se saiba onde fica. (3) Um jogo só online grava pouco. Não abrir sem o EAC não é um risco: o wrapper falha fechado (5.4) e a limpeza restaura a pasta.

#### Regras

1. **Opção.** `AppSettings.OfflineRecordUntested` (bool, padrão `false`), nas Settings como `Allow Offline Record on untested EasyAntiCheat games`, com uma linha de aviso sobre risco de ban. CLI: `settings` mostra e altera.
2. **Resolução** (`OfflineEacResolver.Resolve(GameInfo)`, novo; substitui as chamadas de UI e prepare a `OfflineEacCatalog.Find`):
   - **No catálogo:** devolve a entrada com `Tested = true`, como hoje.
   - **Fora do catálogo e opção ligada:** Steam nativa, `game.Id == game.RawId`, AppId válido. Procura `EasyAntiCheat/settings.json`, sem diferenciar maiúsculas, na raiz da instalação e nas subpastas de primeiro nível. Exige exatamente um. Lê `executable` com o JSON do .NET, tolerando o BOM; troca `\` por `/` e resolve relativo à pasta que contém `EasyAntiCheat`.
   - **Recusa (devolve null) se:** o caminho resolvido sair da instalação (após `GetFullPath`); não terminar em `.exe`; não existir; ou houver mais de um `settings.json`.
   - **Resultado:** `Tested = false`, `Exe` relativo à instalação, `Launcher = null` (vem do comando da Steam, item 4) e `Saves = null` (item 5).
   - **Opção desligada:** null, como hoje para jogos fora do catálogo.
3. **Registro da sessão.** A entrada resolvida (`appId`, `tested`, `exe`, `launcher`, lista de pastas de save) é gravada no diário (5.3) antes de qualquer arquivo entrar na pasta do jogo. `offline-cleanup`, `offline-recover` e `Covers` passam a usar o diário. Com o diário ilegível, usam o catálogo (testados) ou `offline/<appid>/entry.json`, gravado junto com o pedido (não testados). Desligar a opção, atualizar o jogo ou mudar o `settings.json` no meio da sessão nunca impede a limpeza.
4. **Iniciador.** O wrapper passa a `offline-prepare` os argumentos do comando da Steam que terminam em `.exe` (`--command-exe <caminho>`, um por argumento).
   - **Testado:** continua usando o `Launcher` do catálogo.
   - **Não testado:** o iniciador é o único desses caminhos que está dentro da instalação e não é o `Exe`.
   - Zero ou mais de um candidato: recusa (`the game doesn't start through a single launcher in its folder`), com `abandon` como em 5.4. Se o comando da Steam já for o próprio `Exe`, recusa também.
5. **Saves (não testados).** Antes de abrir, copiar de `drive_c/users/steamuser/` as pastas `AppData`, `Documents` e `Saved Games` que existirem, para `games/<appid>/save-backups/<data>/`, como `BackUpSaves` já faz.
   - **Excluir:** `AppData/Local/Temp`, `AppData/Local/Microsoft`, `AppData/LocalLow/Microsoft`, `AppData/Local/D3DSCache`, `AppData/Local/NVIDIA`, `AppData/Local/AMD`, pastas chamadas `Cache`, `GPUCache`, `ShaderCache` ou `CEF`, e links simbólicos (não seguir).
   - **Limite:** 2 GiB no total, medido antes de copiar. Acima disso, recusar com o tamanho e as três maiores pastas, sem abrir o jogo.
   - Manter os 2 últimos backups. Os jogos do catálogo continuam com 5 (5.5), porque o backup deles é só a pasta de saves.
6. **Wrapper.** Trocar o `case` fixo de AppIds (`@APPIDS@`) por: AppId só com dígitos, e existência de `<data>/offline/<appid>/`. Sem essa pasta, `exec "$@"` imediato, como hoje para AppIds fora da lista. O resto de 5.4 não muda. O script continua sem ler o estado como código.
7. **UI.**
   - Testado: botão `Offline Record`, como hoje.
   - Não testado com a opção ligada: botão `Offline Record (untested)` e confirmação reforçada, com o nome do jogo e quatro itens: risco de ban se o jogo conectar; recomendação de pôr a Steam em modo offline antes; o jogo pode não abrir sem o EAC (nada fica na pasta); backup de `AppData`, `Documents` e `Saved Games`, com o tamanho.
   - Opção desligada: `Anti-Cheat Blocks Recording`, como hoje, com uma dica de que a opção existe.
   - `Program.cs` troca `offline.appIds` por um campo por jogo: `offlineRecord: "tested" | "untested" | null`.
8. **Demais usos do catálogo.** `ShaderCompilerCoordinator` (`offlineCapable`) e `CompiledCache` (trava de sessão) passam a usar o resolvedor ou o diário. A lista de uso de `offline-cleanup` e `offline-recover` mostra os testados mais os AppIds com pasta de estado (`KnownAppIds`). Uma sessão pendente de jogo não testado continua visível e limpável com a opção desligada.
9. **Promoção.** Um jogo não testado que funcionar entra no catálogo à mão, como o Elden Ring, com o teste registrado em 5.2. Nada é promovido sozinho.
**Caminhos com link simbólico (revisão de 27/12/2026).** O scan e o comando da Steam podem chegar à mesma biblioteca por caminhos diferentes. Em Debian e Ubuntu, `~/.steam/steam` é um link para `~/.steam/debian-installation`. Neste notebook, o scan grava `~/.steam/steam/steamapps/common/ELDEN RING`, e a Steam passa `~/.steam/debian-installation/steamapps/common/ELDEN RING/Game/start_protected_game.exe`. Na escolha do iniciador (item 4), comparar a pasta do jogo, os candidatos e o executável pelo caminho canônico (`AppPaths.GetCanonicalPath`), e devolver o iniciador como o comando da Steam o escreve.

10. **Testes.** Resolver: com e sem BOM, `\` e `/`, pasta em minúsculas, dois `settings.json`, executável fora da instalação (`..`), inexistente ou sem `.exe`, opção desligada, Flatpak. Iniciador: zero, um ou dois candidatos, e o comando já sendo o exe. Saves: exclusões, link simbólico, limite. Limpeza com a opção desligada no meio e com diário ilegível usando `entry.json`. Wrapper: AppId sem pasta de estado sai sem efeito, e AppId não numérico também. Catálogo sem regressão.

#### O que foi implementado (27/12/2026)

Código e testes concluídos (`OfflineUntestedTests`), sem teste manual com um jogo não testado. Pontos que a especificação deixou abertos e como ficaram:
- **Backups.** Jogo não testado mantém 2 backups (item 5). O catálogo continua com 5 (5.5): o 'como hoje' do item 5 não vale para o código atual.
- **Pedido x preparação.** `offline-prepare` resolve de novo o jogo (a opção precisa estar ligada) e recusa se o `executable` mudou desde o `entry.json` gravado com o pedido.
- **Três maiores pastas** (recusa por tamanho): `AppData/<Local|LocalLow|Roaming>/<pasta>` e `Documents/<pasta>`, `Saved Games/<pasta>`, sem aninhar.
- **Diários antigos** (de jogos do catálogo, sem `entry`) usam o catálogo.
- **CLI:** `settings --offline-untested on|off`; `offline-prepare <appid> [--command-exe <caminho>]...`.
- **UI:** a mensagem `offline-preview` devolve o tamanho do backup para o modal.

#### Fora do escopo
- Detectar se o jogo conectou à rede, ou bloquear a rede do processo.
- BattlEye, Heroic, Lutris, Flatpak.
- Promover jogos ao catálogo automaticamente.

## 6. Fase 4: compilação

Usar o fluxo atual, começando por `--recorded-only`. Com anti-cheat, ele já não copia nada para a pasta do jogo; cobrir isso com teste.

Antes da primeira compilação, copiar `steamapps/shadercache/<appid>`. Se `targetCachePath` for essa pasta, `PrepareDriverCachesForWarmer` com `resetCache` apaga `mesa_shader_cache_sf` inteiro, inclusive o que a Steam baixou (LOTF: a pasta toda tem cerca de 320 MB). Confirmar o caminho e preferir o modo incremental.

### 6.1 Primeiro teste (LOTF, 26/12/2026)

`Recorded Only` compilou as 17.433 pipelines e a pasta do jogo ficou idêntica à de 25/12. Dois achados:

- **Destino errado.** O cache foi para `~/.local/share/Steam/steamapps/shadercache/1501750`, pasta que não é da Steam. A Steam deste sistema fica em `~/.steam/debian-installation`, e o jogo usa `MESA_GLSL_CACHE_DIR=<biblioteca do jogo>/steamapps/shadercache/<appid>` (`logs/shader_log.txt`). O jogo não lê o que foi compilado.
- **Chaves corretas.** A identidade do driver é a mesma (`e7ba452f...`). Dos 26.864 shaders compilados, os 26.864 já estavam entre os 27.345 do cache do jogo: neste driver e versão, não há ganho para o LOTF.

### 6.2 Destino, comparação e aplicação do cache (concluída em 26/12/2026)

Escopo do novo fluxo: jogo **nativo da Steam com driver Mesa**. NVIDIA, Flatpak, Heroic e Lutris mantêm o fluxo atual, exceto pelos itens 1 e 2.

1. **Caminho da Steam.** `GetSteamShaderCachePath`: se `installPath` tiver a forma `<biblioteca>/steamapps/common/<pasta>`, usar `<biblioteca>/steamapps/shadercache/<appid>`. Sem `installPath`, achar a biblioteca pelo `appmanifest_<appid>.acf` nas entradas de `libraryfolders.vdf`; só então cair na raiz da Steam. `MesaBackend` e `NvidiaBackend` hoje passam `null`: precisam chegar ao mesmo caminho.
2. **Raiz da Steam.** Só vale com `steamapps/libraryfolders.vdf` ou `config/libraryfolders.vdf`. Pasta `Steam` só com `shadercache` não é raiz. `GetAllSteamShaderCacheRoots` inclui todas as bibliotecas.
3. **Compilar em separado.** O compilador grava em `<DataDir>/compiled/<appid>/`, nunca no cache do jogo. As limpezas de `PrepareDriverCachesForWarmer` só atingem essa pasta. `shaderless.warmed` feito contra outro destino não conta.
4. **Comparar.** Por pasta de driver (`mesa_shader_cache_sf/<chave>/<gpu>/`), ler `foz_cache_idx.foz` dos dois lados e contar: novos, em comum, só no jogo. Somente leitura.
5. **Adicionar (recomendado).** Acrescenta ao cache do jogo só as chaves que faltam. Nunca remove nem altera entradas existentes.
6. **Substituir.** Troca `foz_cache.foz` e `foz_cache_idx.foz` das pastas de driver compiladas; as demais ficam. Pede confirmação com a contagem do que o jogo perderia.
7. **Desfazer.** Antes de 5 ou 6, copiar os arquivos afetados para `<DataDir>/cache-backups/<appid>/<data>/`, com manifesto e hash. Manter os 2 últimos. Desfazer recusa, sem `--yes`, se o cache mudou depois da aplicação. Recuperação, poda e `Undo` só consideram pastas com o nome que o próprio Shaderless cria (`yyyyMMdd-HHmmss-fffffff`). Qualquer outra pasta ali nunca é apagada. Em 27/12/2026, cópias feitas à mão (`phase0-*`, sem manifesto) foram apagadas pela recuperação no scan.
8. **Segurança da escrita.** Recusar com o jogo aberto, compilação ou sessão offline em andamento, `fossilize_replay` rodando ou arquivo aberto por outro processo. Conferir cabeçalho, versão e coerência entre índice e dados; na dúvida, recusar. Escrever cópia temporária na mesma pasta, conferir, fsync e renomear, dados antes do índice; uma interrupção entre os dois deve ser detectada e desfeita na próxima execução. Verificar espaço em disco antes. Confirmar o formato e a ordem de leitura no `src/util/fossilize_db.c` da Mesa 25.2.8.
9. **UI e CLI.** Nada é aplicado sozinho. Terminada a compilação, o cartão mostra `N new, N already in the game's cache, N only in the game's` e os botões `Add to Game`, `Replace` e, havendo backup, `Undo`. Zero novos: `Nothing new: the game already has all of these`, sem `Add`, e o `Replace` fica visível, mas desabilitado, com um tooltip que explica o motivo (quantos shaders só o cache do jogo tem e seriam removidos, ou que os dois são iguais; com o jogo aberto, `Close the game first`). CLI: `cache-compare`, `cache-add`, `cache-replace [--yes]`, `cache-undo [--yes]`, com `<appid|nome>`. Nesses jogos o selo nunca diz `Cache Installed` nem `Cached`: enquanto falta aplicar, `Compiled, not applied`; depois, `Compiled`, `Compiled (+N new)` ou `Compiled (Partial)`.
10. **Clear Cache / Clear All Caches.** Em jogo deste escopo apagam só `<DataDir>/compiled/<appid>`, nunca o cache da Steam nem os backups. Sem nada novo, `Clear Cache` é o jeito de apagar a cópia compilada duplicada.
11. **Volume.** `Re-Compile` pode gerar milhões de shaders deduzidos. Se os novos passarem de 200.000, avisar em `Add to Game` que o índice maior pode atrasar a abertura do jogo, e pedir confirmação.
12. **Compilações antigas.** Cache em `~/.local/share/Steam/steamapps/shadercache/<appid>` com `shaderless_runtime.stamp`, quando essa pasta não é raiz da Steam: aceitar como origem de `cache-compare` e `cache-add` por `--from <pasta>`. Não mover nem apagar.
13. **Testes** em pastas temporárias, com arquivos foz sintéticos: tudo acima, interrupção em cada passo, dados truncados, versão desconhecida, repetição de `Add` sem efeito, jogo com EAC sem escrita na pasta de instalação, NVIDIA e Flatpak sem regressão.

### 6.3 Faixa da sessão ativa (concluída em 26/12/2026)

Com o jogo aberto ou fechando, a faixa vermelha com comando e `Do not open the game` parece erro. Para `kind=active`: estilo neutro, sem comando, texto `Offline session running. Close the game when you are done; the folder is restored automatically in a few seconds.` e botão do cartão `Offline Session Running`. O vermelho fica só para `pending`. A faixa deve sumir sozinha em até 10 s após a limpeza, sem Rescan.

### 6.4 Recompilar o gravador sem mingw novo (concluída em 26/12/2026)

Quem só usa o programa não compila nada: `Native/d3d12.dll` vai pronta no repositório. Para quem altera `recorder.cpp`, `build-native.sh`:
- testa antes se o compilador conhece `ID3D12StateObject`; se não, explica o motivo e sugere `./build-native.sh --container`;
- `--container` usa docker ou podman com `archlinux` e `mingw-w64-gcc`, código montado só para leitura e saída em pasta temporária. Nunca é escolhido sozinho, pois baixa pacotes;
- aceita um alvo (`recorder`, `dxgi`, `warmer`; padrão: todos), para não refazer o que não mudou;
- nos dois modos, só troca o binário se a compilação passar e as exportações forem iguais às do `.def`.
Atualizar o README.

### 6.5 Parar a compilação (concluída em 26/12/2026)

Fechar o app em 26/12/2026 deixou o lote do compilador rodando sozinho por minutos, com quase toda a CPU, e 5,5 GB em `work/<appid>`.

- Fechar a janela, SIGTERM e Ctrl+C cancelam a compilação e encerram o compilador e o Proton que ele abriu. Só processos iniciados por esta compilação, reconhecidos por PID e pasta de trabalho; nunca por nome, pois o executável de trabalho tem o nome do jogo.
- Botão `Stop` no cartão durante a compilação, com o mesmo efeito. O que já foi compilado é mantido e a próxima compilação continua dali.
- Ao cancelar ou terminar, apagar os temporários de lote (`_warmer_batches`) e devolver `*.full_bak` ao lugar. Na abertura, fazer o mesmo com sobras de uma interrupção, se nenhum compilador daquela pasta estiver vivo. Nunca apagar `games/<appid>/recording.db`.
- `Re-Compile` com mais de 200.000 combinações pede confirmação, com a quantidade e uma estimativa de tempo assim que houver ritmo medido.

### 6.6 Verificação e decisões (26/12/2026)

- Com RADV real e biblioteca da Steam falsa: sobre uma cópia do cache do LOTF, um programa de teste criou 42 shaders sem `Add` e nenhum depois dele. `Undo` devolveu arquivos idênticos.
- A variável que marca a compilação chega a todos os processos do Wine, inclusive ao `wineserver`.
- O `vkd3d-proton.cache` compilado não é aplicado: o jogo o lê da própria pasta de instalação, que não é tocada.
- Compilação automática ao fechar o jogo nunca pergunta: acima de 200.000 combinações, não compila e informa no cartão.
- `Clear All Caches` continua apagando o cache global da Mesa e os da Steam Flatpak; o da Steam nativa fica.
- Falta conferir com o usuário: `Stop`, fechar a janela durante a compilação e o visual do app.

### 6.7 Janela congelada ao minimizar

- **Sintoma:** ao minimizar e restaurar a janela durante uma compilação, ela deixa de desenhar quadros novos; o app continua trabalhando.
- **Confirmado:** app real, AMD, GNOME Wayland, WebKitGTK 2.52, com `GDK_BACKEND=x11`. Os mesmos passos com `GDK_BACKEND=wayland` não congelam.
- **Regra:** `wayland,x11` só em sessão Wayland sem GPU NVIDIA; nos demais casos, `x11`. `SHADERLESS_WINDOW_BACKEND=x11|wayland` força a escolha. O valor vale só para a janela: Steam e jogos abertos pelo Shaderless não o recebem.
- **Em aberto:** não se sabe o que exatamente dispara o problema no WebKit. Sessões NVIDIA e X11 continuam no modo antigo e ainda podem congelar.

### 6.8 Cache compilado em separado na NVIDIA

**Problema (notebook, 27/12/2026).** Nightreign, Steam nativa, RTX 4050 Mobile, driver 595.112.07, GE-Proton10-34. A primeira compilação (`Recorded Only`, 6.889 pipelines) apagou o cache que o jogo tinha montado: o cartão foi de 311,8 MB para 42,78 MB, sem backup. Causa: sem `shaderless_runtime.stamp` anterior, `PrepareDriverCachesForWarmer` considera que o runtime mudou (`stampChanged`) e apaga os `.bin`/`.toc` de `nvidiav1/GLCache` e os `*.cache*` de `VKD3D_shader_cache` (`ProtonRunner.cs`, cerca da linha 3780). É o comportamento da v0.3.0; o escopo de 6.2 deixou a NVIDIA de fora.

**Objetivo.** Na NVIDIA, o mesmo contrato da Mesa em 6.2: compilar em separado, comparar, `Add to Game`, `Replace` e `Undo`, e nada aplicado sozinho.

**Escopo.** Jogo nativo da Steam, driver proprietário da NVIDIA. Flatpak, Heroic e Lutris mantêm o fluxo atual, exceto o item 1.

#### Fatos conhecidos (código e disco)

| Fato | Origem |
|---|---|
| Cache que o jogo lê: `<biblioteca>/steamapps/shadercache/<appid>/nvidiav1/GLCache/<chave A>/<chave B>/`, com pares `.bin`/`.toc` | Disco; `GameLauncher.cs`; hook do Proton |
| `.toc`: cabeçalho de 32 bytes (`CDVN` ou `NVDC`) + entradas de 24 bytes: chave de 16 bytes (`k0`, `k1`), deslocamento `u32` e tamanho `u32` no `.bin`. No `.bin`, cada registro tem 32 bytes + carga | `IsNvdcHeader`, `ProtonRunner.cs` (cerca das linhas 4840 e 5278) |
| As cargas são zstd com dicionário. O ID do dicionário vem do registro `_NVDICT_` ou do quadro zstd. Sem dicionário igual, o driver não lê o registro | `TryGetNvidiaCacheDictId`, `CaptureNvidiaDictionarySeed` |
| Arquivos somente leitura: `steam_shader_cache` (da Steam), `steamapp_merged_shader_cache`, `shaderless_partN` (N ≥ 1). Escrita do jogo: `steamapp_shader_cache*.bin` | `IsNvidiaReadOnlyCacheFileName` |
| `PackNvidiaGlCacheDirectory` já deduplica por (`k0`, `k1`) e limita cada `.bin` a cerca de 1,72 GiB (o driver trunca em 2 GiB) | `ProtonRunner.cs`, linha 6330 |
| O `user_settings.py` instalado no Proton (aqui, `GE-Proton10-34`) roda em toda abertura pela Steam: junta os `steamapp_shader_cache*` em partes somente leitura e monta `__GL_SHADER_DISK_CACHE_READ_ONLY_APP_NAME` com as partes encontradas | `ProtonRunner.cs`, cerca das linhas 7057 e 7313 |
| Depois da compilação: um único par `steamapp_merged_shader_cache`, com 5.009 entradas e cabeçalho `CDVN 0000 0300 …` | Disco |
| `vkd3d-proton.cache` compilado não é aplicado (6.6). Vale igual aqui | 6.6 |

#### Fase 0: confirmar antes de implementar

Num cache real do jogo e numa cópia descartável:
1. **Cabeçalho.** Comparar os 32 bytes de dois caches do mesmo jogo e driver (o do jogo, de antes de compilar, e um compilado). Descobrir quais campos mudam com o driver, a GPU ou o executável. Se os cabeçalhos diferirem e não der para explicar o motivo, `Add` recusa.
2. **Chaves.** Compilar em separado as mesmas pipelines já presentes no cache do jogo e conferir se as chaves coincidem, como foi feito na Mesa (6.1). Se não coincidirem, a comparação não tem valor, e o fluxo para aqui: devolver a dúvida.
3. **Leitura de partes novas.** Abrir o jogo pela Steam com uma `shaderless_partN` a mais, que contenha só chaves novas, e confirmar no log do hook ou no `READ_ONLY_APP_NAME` que o driver a lê. Repetir sem o hook (um Proton sem o `user_settings.py`). Se sem o hook a parte não for lida, registrar isso: `Add` vai exigir o hook (item 5).
4. **Dicionário.** Com o cache do jogo como doador, confirmar que a compilação em separado sai com o mesmo ID de dicionário.

Registrar os resultados nesta seção, com data, antes da Fase 1.

**Sessão 1 (notebook, 27/12/2026).** O cache compilado (5.008 entradas) foi para `cache-backups/2622380/phase0-2026-12-27-compiled/`, e a pasta do jogo foi esvaziada. Com cerca de 5 min de jogo normal pela Steam, com EAC, o jogo gravou 5.035 entradas na mesma pasta-folha. O hook as juntou em `steamapp_merged_shader_cache`. Script: comparação de `.toc` e `_NVDICT_`.
- **Item 1, cabeçalho:** os 32 bytes são idênticos. Mesmo driver, GPU e executável dão o mesmo cabeçalho.
- **Item 2, chaves:** 5.007 das 5.008 chaves compiladas estão no cache do jogo, além de 28 que só o jogo tem. As chaves coincidem, e a comparação vale.
- **Item 4, dicionário:** os IDs são diferentes (compilado `0x644bdad7`, jogo `0x04bb99e8`). Em comum, só 9 de 5.007 cargas têm o mesmo tamanho: os mesmos shaders, comprimidos com outro dicionário. Um cache que começa vazio gera um dicionário próprio. Copiar registros entre arquivos de dicionários diferentes não é seguro. O doador (6.8, item 2) não ajuda quando o cache do jogo ainda não existe.

**Sessão 2 (notebook, 27/12/2026).** O cache do jogo da sessão 1 foi para `cache-backups/2622380/phase0-2026-12-27-game-session1/`. Na pasta-folha ficou só o compilado, como `shaderless_part1` (dicionário `0x644bdad7`).
- **Item 3, leitura com o hook:** o processo do jogo recebeu `__GL_SHADER_DISK_CACHE_READ_ONLY_APP_NAME=steamapp_merged_shader_cache;shaderless_part1;steam_shader_cache` e manteve `shaderless_part1.bin`/`.toc` abertos.
- **Leitura com dicionário diferente:** em cerca de 5 min nos mesmos lugares, o jogo gravou só 28 entradas novas, contra 5.035 na sessão 1. Nenhuma delas está na `part1`, e as 28 são exatamente as que só o jogo tinha na sessão 1. O driver leu e usou a parte, mesmo com dicionário diferente do arquivo de escrita: o dicionário vale por arquivo.
- Ao fim, o cache da sessão 1 foi devolvido, conferido por hash.
- **Sem o hook:** não testado. O `READ_ONLY_APP_NAME` da Steam sozinha não inclui `shaderless_partN`, então, sem o hook, a parte não é lida.

**Consequência para a Fase 1:**
- `Add` grava cada `shaderless_partN` nova com o `_NVDICT_` do compilado, copiando o registro de dicionário e os registros novos sem recomprimir. Dicionário diferente do cache do jogo deixa de ser motivo de recusa; cabeçalho diferente continua sendo.
- `Add` exige o hook instalado e atualizado no Proton do jogo (item 5).

#### Fase 1: implementação

1. **Nunca apagar sem cópia (todos os fluxos NVIDIA, inclusive Flatpak, Heroic e Lutris).** Quando `PrepareDriverCachesForWarmer` for apagar arquivos de um cache que o jogo lê, primeiro movê-los para `<DataDir>/cache-backups/<appid>/<data>/`, com o mesmo manifesto de 6.2, item 7. Manter os 2 últimos backups, com aviso de espaço em disco. Este item pode ir antes dos demais.
2. **Compilar em separado.** Igual a 6.2, item 3: o warmer grava em `<DataDir>/compiled/<appid>/nvidiav1/GLCache/…`. O cache do jogo entra só como doador de dicionário, aberto somente para leitura (`GetNvidiaDictionaryDonorRoots`). As limpezas de `PrepareDriverCachesForWarmer` só atingem a pasta separada. O `vkd3d-proton.cache` também vai para a pasta separada.
3. **Formato por driver.** Separar o que é da Mesa em `CompiledCache.cs` (pastas `mesa_shader_cache_sf`, `FozDb`) atrás de uma interface pequena, com operações de listar pastas de driver, comparar, adicionar, substituir e conferir. Uma implementação para Fossilize (Mesa) e outra para NVDC (NVIDIA). `CompiledCache.Applies(game, driver)` passa a valer para Mesa ou NVIDIA proprietária. Backup, `Undo`, `Recover`, travas e UI ficam iguais para os dois.
4. **Comparar.** Por pasta-folha de `GLCache` (`<chave A>/<chave B>`), ler as chaves de todos os `.toc` dos dois lados, tanto os de escrita quanto os somente leitura, ignorando `_NVDICT_`. Contar: novos, em comum e só no jogo. Somente leitura. Pasta-folha que só existe de um lado: tudo nela conta como novo ou como só do jogo.
5. **Adicionar (recomendado).** Para cada pasta-folha com chaves novas, gravar uma `shaderless_partN` nova (N = maior existente + 1) só com os registros novos, copiados sem alteração, com deslocamentos recalculados, cabeçalho do jogo e, primeiro, o registro `_NVDICT_` do compilado (o dicionário vale por arquivo, sessão 2). Cada `.bin` fica abaixo do limite de parte. Nunca altera os arquivos que já existem.
   - Recusar se o cabeçalho do compilado diferir do cache do jogo (Fase 0, item 1). A mensagem sugere `Replace`. Dicionário diferente não é motivo de recusa (sessão 2). **Revisto em 6.9:** com cache do jogo de outro dicionário, o hook ignora a parte nova e depois a apaga.
   - Partes novas só são lidas com o hook (sessão 2). Com o hook ausente ou desatualizado no Proton do jogo, reinstalá-lo antes (`EnsureProtonLocalShaderCacheSetting`, o mesmo caminho de hoje) ou recusar, explicando o motivo.
6. **Substituir.** Nas pastas-folha compiladas, trocar todos os pares `.bin`/`.toc` do jogo, exceto `steam_shader_cache` (da Steam), pelos compilados. As outras pastas-folha ficam como estão. Pedir confirmação informando quantas chaves o jogo perderia.
7. **Desfazer, segurança da escrita e volume.** Os mesmos de 6.2, itens 7, 8 e 11, trocando "dados antes do índice" por "`.bin` antes do `.toc`". Recusar também com `steamapp_shader_cache*` aberto por algum processo e com o hook do Proton rodando.
8. **UI e CLI.** As mesmas de 6.2, itens 9 e 10, sem distinguir o driver. Em jogo deste escopo, o selo nunca diz `Cache Installed`. O resumo do cartão e o tamanho em disco contam a pasta separada e o cache do jogo em linhas diferentes, para que uma compilação não pareça ter diminuído o cache.
9. **Compilações antigas.** Um cache do jogo com `shaderless_runtime.stamp` foi gravado por compilação direta (como o do Nightreign neste notebook) e é tratado como cache do jogo normal. Não migrar nada.
10. **Testes** em pastas temporárias, com pares NVDC sintéticos (cabeçalho, `_NVDICT_`, registros com carga qualquer): contagens, `Add` idempotente, `Add` que não altera arquivos existentes, limite de parte respeitado, recusa por cabeçalho diferente, `Add` aceito com dicionário diferente e parte nova começando pelo `_NVDICT_` do compilado, `Replace` preservando `steam_shader_cache`, interrupção entre `.bin` e `.toc`, item 1 movendo para backup em vez de apagar, Mesa sem regressão.

#### Fase 1: o que foi implementado (27/12/2026)

- **Item 1.** `PrepareDriverCachesForWarmer(..., backupKey)` lista o que o reset apagaria (`.bin`/`.toc` do `GLCache`, `*.cache*` do vkd3d, `vkd3d-proton.cache` da pasta do jogo, `DXVK_state_cache` e demais pastas) e o move com `CompiledCache.MoveToBackup`. Se o backup falhar (sem espaço, erro de E/S), nada é apagado, o carimbo não é gravado e a compilação para com o motivo. Vale quando o compilador grava no cache do próprio jogo e a NVIDIA foi detectada (Flatpak, Heroic e Lutris, e a Steam nativa antes do item 2). A pasta de backup é o AppId para Steam nativa; para as demais, `<fonte>-<id>`. A restauração é pelo `Undo` (Steam nativa) ou, à mão, de `files/`. Uma interrupção é desfeita pelo `Recover`, chamado no scan.
- **Itens 2 e 3.** `CompiledCache.Applies(game, driver)` vale para Mesa ou NVIDIA. O compilador grava em `<DataDir>/compiled/<appid>/nvidiav1/GLCache/…`; o `GLCache` do jogo entra só como doador de dicionário. Formatos em `CompiledCacheFormat.cs` (`ICacheFormat`, `FossilizeFormat`) e `NvdcFormat.cs`; o motor (backup, `Undo`, `Recover`, travas) é o mesmo.
- **Item 4.** Chaves lidas de todos os `.toc` de cada pasta-folha, sem `_NVDICT_`. Pasta-folha só do jogo conta em `only in the game's`; o que o `Replace` perderia exclui as chaves do `steam_shader_cache`, que ele preserva.
- **Item 5.** Uma `shaderless_partN` por dicionário de origem (e mais de uma se passar do limite), `_NVDICT_` primeiro. O cabeçalho do jogo comparado é o dos arquivos que não são `steam_shader_cache` (se só houver esse, o dele). Exige o hook atual (`EnsureShaderCacheHook`, reinstala se estiver velho).
- **Itens 6 e 7.** `Replace` troca os pares compilados e apaga os do jogo que não têm par compilado, menos `steam_shader_cache`. Recusa com `steamapp_shader_cache*` aberto, com um processo `proton` do AppId rodando (cmdline e `SteamAppId` no `environ`) e sem o hook quando cria `shaderless_partN`.
- **Itens 8 e 9.** UI e CLI já eram por `Applies`; `Clear Cache` e `Clear All Caches` na NVIDIA nativa agora apagam só a pasta compilada. Nada é migrado.
- **Item 10.** `NvidiaBackupTests.cs` e `NvdcCacheTests.cs`; os testes da Mesa continuam passando. Falham só as 2 já conhecidas.

#### Fora do escopo

- Ler ou converter as cargas (a carga não é descomprimida em nenhum momento).
- Aplicar o `vkd3d-proton.cache`.
- Flatpak, Heroic e Lutris (exceto o item 1).

#### Teste manual

No notebook: compilar o Nightreign (`Recorded Only`), conferir que o cache do jogo não mudou, comparar, fazer `Add`, jogar alguns minutos, conferir no hook que a parte nova foi lida e fazer `Undo`. Em seguida, com o LOTF, compilar a partir dos arquivos do jogo (Unreal 5.1), para ter um volume maior.

**Resultado (notebook, Nightreign, 27/12/2026):**
- **Compilação:** `Recorded Only` gravou em `compiled/2622380/` (5.008 entradas). Os hashes do cache do jogo (`nvidiav1`, `VKD3D_shader_cache`, `mesa_shader_cache_sf`) ficaram idênticos.
- **Comparação:** `1 new, 5,007 already in the game's cache, 28 only in the game's`, igual ao script independente. Com o cache do jogo como doador, o compilado saiu com o dicionário do jogo (`0x04bb99e8`).
- **Add:** criou `shaderless_part1` (1 entrada + `_NVDICT_`) e um backup. Aberto pela Steam, o jogo recebeu `READ_ONLY_APP_NAME=steamapp_merged_shader_cache;shaderless_part1;steam_shader_cache` e manteve a parte aberta.
- **Trava:** com o jogo aberto, `cache-undo` recusou sem alterar nada. Os processos `proton` têm `SteamAppId` e `SteamGameId` iguais ao do jogo, como a detecção de Proton rodando supõe.
- **Undo:** depois de fechar o jogo, o cache voltou aos hashes de antes da compilação.
- **Revisão:** `Add` sobre cópias reais (um subconjunto de 1.000 chaves do jogo e o compilado de outro dicionário) gerou uma parte com as 4.034 chaves que faltavam, com registros idênticos byte a byte e o `_NVDICT_` do compilado. Repetir `Add` não fez nada, e `Undo` devolveu os originais.
- **Falta:** o LOTF com volume maior.

### 6.9 Hook do Proton na NVIDIA: pasta certa e nada apagado

**Origem.** A issue #11 do projeto original relata que o hook (`user_settings.py`, gerado por `BuildProtonUserSettingsScript`) escolhe a pasta-folha do `GLCache` com o `.bin` mais novo, e que a Steam pode deixar mais nova uma pasta pequena, sem as partes do Shaderless. Ao ler o código em 28/12/2026 apareceram mais dois problemas, com dicionários.

**Reproduzido em 28/12/2026.** As funções do hook do `main` (`68cc4f2`), executadas em Python com pares NVDC sintéticos. Não foi testado com o driver.

| # | Situação | Resultado hoje |
|---|---|---|
| A | Pasta com `merged` e `shaderless_part1`; outra pasta-folha, pequena e mais nova | `shaderless_part1` some do `READ_ONLY_APP_NAME`. Não é lida |
| B | `merged` com um dicionário e `shaderless_part1` com outro | A parte fica fora do `READ_ONLY_APP_NAME`. Não é lida |
| C | Igual a B, na abertura seguinte a uma sessão em que o jogo gravou algo | O hook **apaga** a `shaderless_part1` |
| D | Só `shaderless_part1`; o jogo gravou 28 entradas com dicionário próprio | O hook **apaga as 28 entradas do jogo** a cada abertura |

**Correção de 6.8.** O item 5 da Fase 1 diz que dicionário diferente não impede o `Add`. A sessão 2 só provou que o driver lê **uma** parte cujo dicionário difere do arquivo de escrita, sem `merged` presente. Com `merged` de outro dicionário, o hook ignora a parte e depois a apaga (B e C). O teste manual do Nightreign não mostrou isso porque o cache do jogo foi o doador, e os dicionários eram iguais. Quem compila **antes** de o jogo ter cache cai em D ou em B.

**Objetivo.** Toda parte aplicada é lida, qualquer que seja a pasta mais nova, e o hook nunca apaga cache válido.

**Ordem.** Parte 1: itens 1 a 10, num commit, sem esperar teste no notebook. Depois a Fase 0. A Parte 2 depende do resultado dela.

#### Parte 1: implementação

1. **Todas as pastas-folha (caso A).** Trocar a escolha por data pela união. Em `_build_ro_names`, percorrer todas as pastas-folha da raiz ativa que tenham algum par válido (`.bin` maior que 64 bytes, com `.toc`). Se a raiz ativa não tiver nenhuma, usar a primeira raiz de `gl_roots` que tenha, como hoje.
   - Os nomes de todas as pastas entram na lista, sem repetição. Os bytes de cada grupo (`shaderless_g<tag>` ou sem tag) são somados entre as pastas; a ordem dos grupos, das partes, dos `extra` e do `steam_shader_cache` continua a de hoje.
   - Um nome sem arquivo numa das pastas não atrapalha: na sessão 2 (6.8), `steamapp_merged_shader_cache` estava na lista sem existir, e a `part1` foi lida.
   - Preferir a pasta que tem `shaderless_*`, como sugere a #11, não basta: duas pastas podem ter partes.
2. **Dicionário por pasta.** O filtro atual continua, calculado em cada pasta-folha separadamente. O dicionário ativo de uma pasta é o do primeiro nome da lista ordenada que existe nela. Um nome só sai da lista se conflitar em **todas** as pastas em que existe com dicionário conhecido.
3. **Não apagar por dicionário (casos C e D).** Em `_merge_nv_runtime_buckets`:
   - parte (`shaderless_*`) ou `merged` com dicionário diferente do `target_dict`: não apagar, não usar como destino e não contar as chaves dela;
   - `steamapp_shader_cache*` com dicionário diferente: não apagar nem juntar; deixar onde está, com o mesmo nome, para o driver continuar usando;
   - `_ensure_slot` também não pode gravar numa parte de outro dicionário: hoje ele só confere o cabeçalho e o tamanho, e contava com a parte já ter sido apagada. Pular para o próximo número;
   - custo aceito: a limpeza era proposital no projeto original, para tirar sobras de um cache antigo. Sem ela, sobras ocupam disco até o `Clear Cache` ou um `Replace`. É melhor que apagar cache válido;
   - continuam iguais: a remoção de pares inválidos (64 bytes ou menos, ou sem `.toc`), a de `steam_shader_cache` que é o mesmo arquivo do `merged`, e a dos `steamapp_shader_cache*` já juntados. Estes últimos só podem ser apagados depois de as partes de destino serem fechadas sem erro.
4. **`Add` só do que será lido (caso B).** Até a Parte 2, `NvdcFormat` recusa `Add` numa pasta-folha em que o dicionário de alguma parte nova difira do dicionário ativo do cache do jogo, calculado como no item 2. Mensagem, em inglês: o cache compilado usa outro dicionário, e o driver não o leria junto com o do jogo; compilar de novo, agora que o jogo tem cache, e então adicionar. O doador (6.8, item 2) faz a nova compilação sair com o dicionário do jogo. Pasta-folha sem cache do jogo aceita `Add` normalmente. `Replace` não muda.
   - Se houver recusa em alguma pasta-folha, nada é aplicado em nenhuma.
5. **C# igual ao Python.** `BuildNvidiaReadOnlyAppNames` segue os itens 1 e 2, porque o compilador usa a mesma lista. `FindNewestNvidiaLeafDirectory` sai se ficar sem uso. Mudar a versão do hook em `ShaderCacheHookTag`, para que os Protons instalados sejam atualizados na abertura do app.

#### Testes da Parte 1

Com pares NVDC sintéticos e o `user_settings.py` gerado, executado por `python3`, como em `Part1SafetyTests.cs`. Python e C# devem dar a mesma lista em cada caso de lista.
- A, com a pasta pequena mais nova e com ela mais velha: `shaderless_part1` presente nos dois.
- Partes em duas pastas-folha: todos os nomes, sem repetição.
- Mesmo nome compatível numa pasta e em conflito na outra: fica na lista.
- B: a parte fica fora da lista e continua no disco.
- C e D: depois do hook, todos os arquivos de outro dicionário continuam iguais, byte a byte, e o que é compatível é juntado como hoje.
- Entrada nova do jogo com `part1` de outro dicionário: nada é gravado na `part1`.
- Duas execuções seguidas do hook: a segunda não muda nada.
- `Add` recusado no caso B sem alterar arquivos, e aceito em pasta sem cache do jogo.
- Uma instalação com o hook de versão anterior é atualizada.
- O teste do Lutris em `Part1SafetyTests.cs` (cerca das linhas 2696 a 2760) exige hoje que a `shaderless_part5` e o `steamapp_shader_cache0`, de outro dicionário, sejam apagados. Mudar para exigir que os dois fiquem. As outras verificações dele continuam, inclusive a de que a chave incompatível não entra no `merged`.

Critério: nenhuma falha além das 2 já conhecidas.

#### Parte 1: o que foi implementado (28/12/2026)

- **Itens 1 e 2.** `_leaf_dirs` e `_build_ro_names` no hook; `FindNvidiaLeafDirectories` e `BuildNvidiaReadOnlyList` no C#, que também devolve o dicionário ativo de cada pasta-folha.
- **Item 3.** `_merge_nv_runtime_buckets` não apaga por dicionário, `_ensure_slot` pula parte de outro dicionário e os `steamapp_shader_cache*` juntados só são apagados depois de fechar o destino.
- **Item 4.** `NvdcFormat.Check` recusa o `Add`.
- **Item 5.** Hook `v9` (um `v8` sem o item 7 chegou a ser gravado pela suíte nos Protons do desktop); `FindNewestNvidiaLeafDirectory` saiu.
- **Testes.** `NvdcHookTests.cs`. Mudaram o teste do Lutris e, em `NvdcCacheTests.cs`, os que aceitavam `Add` com outro dicionário. Falham só as 2 já conhecidas.
- **Item 6.** `GetGameCacheDictionaryMismatchReason` nas três cadeias; `CaptureNvidiaDictionarySeedsApart` e `ApplyNvidiaDictionarySeedsApart`. Pasta-folha do jogo sem dicionário ativo (só `steamapp_shader_cache*`): a semente sai desses arquivos, como antes.
- **Item 7.** No hook, só entra em `joined` o que foi copiado.
- **Item 8.** No hook, o `hdr` vem dos arquivos de destino e, só na falta deles, do maior `steamapp_shader_cache*`. Resolve o teste do item 7.
- **Item 9.** `FindNvidiaDictRecord`, usado pela semente e pelo motivo de recompilação.
- **Item 10.** `statusTitle` em `UiAssets.cs`, sem teste automatizado.
- **Versão.** Hook `v10`.

#### Parte 1: revisão (28/12/2026)

Os itens 1 a 5 seguem a especificação. A revisão achou um buraco nela: a recusa do item 4 manda compilar de novo, mas isso não troca o dicionário. Confirmado com testes sintéticos:
- `CaptureNvidiaDictionarySeed` recebe também a pasta compilada e escolhe o dicionário com mais bytes, que costuma ser o do compilado antigo. Vale até numa compilação do zero.
- Na compilação incremental, `ApplyNvidiaDictionarySeed` não faz nada, porque o compilado já tem dicionário.
- A semente vai só para a pasta-folha mais nova (o critério do caso A) e pode ser a do `steam_shader_cache`, que não é o dicionário ativo do item 2.

Sem os itens abaixo, a única saída do usuário é `Clear Cache` e compilar, e nem sempre basta. Eles entram no mesmo commit da Parte 1.

6. **Compilar de novo resolve a recusa.** Só para a compilação em separado (`compiledApart`); os outros fluxos ficam como estão.
   - **Quando recomeçar:** se alguma pasta-folha do compilado tiver entradas com dicionário diferente do ativo do cache do jogo na mesma pasta (`BuildNvidiaReadOnlyList(...).ActiveDictIds`), isso é um motivo de recompilação, na mesma cadeia de `GetRuntimeCacheStampMismatchReason`: `ShaderCompilerCoordinator` (cerca da linha 181) e `GameManager` (cerca das linhas 292 e 315). A compilação passa a ser completa e parte da pasta compilada limpa. O cache do jogo não é tocado. Texto do motivo: `game cache dictionary changed`. Incluir também na lista de `StaleReason` que o `ShaderCompilerCoordinator` reconhece logo acima, porque ela compara textos exatos.
   - **De onde vem a semente:** uma por pasta-folha do cache do jogo, com o dicionário ativo dela, tirado do primeiro arquivo da lista que tenha esse registro `_NVDICT_`. O compilado antigo só serve de doador nas pastas-folha que o jogo não tem.
   - **Onde gravar:** só em pasta-folha do compilado sem nenhum par válido, para nunca sobrescrever entradas. Uma pasta-folha que fique só com o dicionário já é ignorada por `Diff`, então `Replace` não apaga o cache do jogo por causa dela (testado).
7. **Cabeçalho diferente também não apaga.** Em `_merge_nv_runtime_buckets`, um `steamapp_shader_cache*` válido com cabeçalho diferente de `hdr` fica onde está. Hoje ele entra em `joined` sem ter sido copiado e é apagado.

**Decisões sobre as dúvidas da implementação**
- **Jogo só com `steamapp_shader_cache*`:** aceitar o `Add`, como está. É a situação medida na sessão 2 de 6.8: o driver leu a parte, e as entradas do jogo ficam no arquivo dele.
- **Compilado com dois dicionários, em pasta sem cache do jogo:** aceitar, como está. Nada é apagado, e só um grupo é lido até a Parte 2.

**Testes dos itens 6 e 7**
- Jogo `0x22` e compilado maior e mais novo `0x33`: há motivo de recompilação, e a semente é `0x22`. Com dicionários iguais, ou sem cache do jogo naquela pasta, não há motivo.
- Duas pastas-folha no jogo, a pequena mais nova: cada uma recebe a própria semente.
- `steam_shader_cache` maior que o `merged`, com outro dicionário: a semente é a do `merged`.
- Semente em pasta-folha com par válido: nada muda no disco.
- Ciclo completo: `Add` recusado, pasta compilada recomeçada com a semente, entradas novas com ela, `Add` aceito, e o hook lista a parte.
- `Replace` com uma pasta-folha compilada só com o dicionário: o cache do jogo nela fica igual.
- `steamapp_shader_cache*` com outro cabeçalho: igual, byte a byte, depois de duas execuções do hook.

#### Parte 1: segunda revisão (28/12/2026)

Itens 6 e 7 conferidos. Três ajustes a mais, no mesmo commit, também já feitos e conferidos:

8. **Cabeçalho de referência do hook.** Em `_merge_nv_runtime_buckets`, `hdr` passa a ser o do primeiro arquivo de destino que exista como par válido, na ordem em que o hook os usa: `merged` e depois `shaderless_partN`, ou as partes do jogo quando há `game_tag`. Só na falta deles vale o do maior `steamapp_shader_cache*`, como hoje. O `steam_shader_cache` não conta, porque não é destino.
   - É a mesma regra do dicionário: o que já existe é a referência, e o que difere fica onde está. Evita também que arquivos de dois cabeçalhos troquem de referência a cada abertura.
   - Custo aceito: se o driver mudar e continuar na mesma pasta-folha, as entradas novas ficam no arquivo de escrita do jogo, sem serem juntadas. Um arquivo novo tende a ter dicionário próprio, e aí o item 3 já não o juntaria.
9. **Sem recompilação sem fim.** `GetGameCacheDictionaryMismatchReason` só dá motivo se o registro `_NVDICT_` do dicionário ativo puder ser extraído de algum arquivo da lista naquela pasta-folha. Sem ele não há semente, a compilação sairia de novo com outro dicionário, e o jogo ficaria desatualizado para sempre, com uma compilação completa a cada vez. Nesse caso o `Add` continua recusando.
10. **Explicar o motivo no cartão.** Em `UiAssets.cs` (cerca da linha 2135), dar a `game cache dictionary changed` uma `statusTitle`, como a de `launch options changed`: `The game's own NVIDIA cache uses a different compression dictionary than your last compile. Click Re-Compile to rebuild it so the driver can read both.` O texto do selo, `Stale (game cache dictionary changed)`, fica.

**Testes dos itens 8 e 9**
- `Hook_KeepsAWriteFile_WithAnotherHeader` passa como está.
- `merged` com um cabeçalho e um único `steamapp_shader_cache*`, maior, com outro: nada muda em duas execuções.
- Sem `merged` e sem partes: o maior `steamapp_shader_cache*` vira o `merged`, como hoje, e o de outro cabeçalho fica igual em duas execuções.
- Cache do jogo com dicionário conhecido só pelos quadros zstd, sem registro `_NVDICT_`, e compilado com outro: sem motivo de recompilação, e `Add` recusado.

**Decisão:** pasta do jogo que só tem `steamapp_shader_cache*` dá a semente a partir deles, como foi implementado.

#### Fase 0: dois dicionários ao mesmo tempo (notebook)

Pergunta: o driver lê duas partes somente leitura com dicionários diferentes na mesma pasta-folha? O filtro do hook supõe que não. Isso nunca foi medido.

Usar o Nightreign e os backups de 6.8: `phase0-2026-12-27-game-session1` (dicionário `0x04bb99e8`, 5.035 entradas) e `phase0-2026-12-27-compiled` (`0x644bdad7`, 5.008 entradas). Antes, conferir que o driver ainda é o 595.112.07; com outro driver, refazer os dois caches. Copiar o cache atual do jogo para fora e devolvê-lo no fim, conferido por hash.

1. Montar a pasta-folha com `merged` = 1.000 entradas do cache do jogo e `shaderless_part1` = as cerca de 4.000 restantes, tiradas do compilado.
2. Usar no Proton uma cópia do hook sem o filtro de dicionário. Manter o Shaderless fechado, porque ele reinstala o hook ao abrir. Conferir no `environ` do jogo que os dois nomes estão na lista, nesta ordem.
3. Jogar cerca de 5 min nos mesmos lugares das sessões 1 e 2 e contar as entradas novas gravadas.
4. Restaurar a montagem do passo 1 e repetir com a `part1` antes do `merged` na lista.

| Entradas novas | Leitura |
|---|---|
| Cerca de 28 | As duas partes foram lidas |
| Cerca de 4.000 | Só o `merged` foi lido |
| Cerca de 1.000 | Só a `part1` foi lida |
| Cerca de 5.000 | Nenhuma foi lida |

Registrar o resultado aqui, com data, antes da Parte 2. Um valor longe desses quatro: parar e devolver a dúvida.

#### Parte 2: conforme a Fase 0

- **As duas são lidas, nas duas ordens:** tirar o filtro de dicionário (Python e C#) e a recusa do item 4. No hook, os `steamapp_shader_cache*` de outro dicionário passam a ser juntados numa parte do mesmo dicionário, ou numa nova, com o `_NVDICT_` deles primeiro.
- **Qualquer outro resultado:** o filtro e a recusa ficam. Corrigir o texto do item 5 de 6.8.

#### Fora do escopo

- `PackNvidiaGlCacheDirectory`, que também separa por dicionário nos fluxos de Flatpak, Heroic e Lutris. O hook é o mesmo para todos, então os itens 1 a 3 valem para eles também.
- Converter cargas de um dicionário para outro.
- Parte que o hook cria quando as outras enchem (perto de 1,72 GiB): ela não recebe cópia do `_NVDICT_`, cuja chave já está no `merged`. Já era assim na v0.3.0; o efeito no driver não foi medido.

#### Teste manual

No notebook, depois da Parte 1: com o `Add` feito no Nightreign, criar à mão uma segunda pasta-folha com uma cópia pequena de um par válido e data mais nova. Abrir pela Steam e conferir que `shaderless_part1` está no `READ_ONLY_APP_NAME` e aberta pelo jogo. Fechar, abrir de novo, conferir que ela continua no disco e apagar a pasta criada.

## 7. Testes

Automatizados, com pastas temporárias e `TestDataDirOverride`:
- arquivos FromSoftware em minúsculas, maiúsculas e mistos;
- Oodle: hash errado é recusado; falha de download gera mensagem clara;
- `Install` e `TryAutoInstall` continuam recusando EAC;
- cada recusa de `offline-prepare`, sem deixar arquivos;
- interrupção após **cada** passo da preparação e da limpeza, seguida de nova limpeza: pasta igual à original;
- DLL de terceiro com nome nosso não é apagada;
- falha na importação preserva o banco e limpa a pasta;
- diário corrompido bloqueia;
- wrapper: todas as linhas da tabela, caminhos com espaço, código de saída, `TERM`;
- jogo dado como inativo mesmo com o iniciador nos argumentos do wrapper.

Critério: nenhuma falha além das 2 já conhecidas.

Manuais, com o usuário, **Steam offline** e `monitor-eac.py` rodando:
1. LOTF: nenhum sinal do EAC; `shaderless.log` confirma o carregamento; pipelines > 0. O LOTF traz Streamline em `Plugins`, fora da pasta do exe: se o log não aparecer, investigar `dxgi.dll`.
2. A variável do nonce chega ao jogo dentro do contêiner da Steam.
3. Botão "Parar" da Steam e `kill -9` no wrapper: a próxima abertura limpa ou bloqueia.
4. Pasta restaurada, comparada com `pasta-lotf.txt` e `pasta-nightreign.txt`.
5. Repetir no Nightreign.
6. Compilar e medir com o MangoHud antes e depois. Não há resultado confirmado em AMD; relatar o número, mesmo sem ganho.

Só abrir online depois de 1 a 4 passarem.

## 8. Riscos que permanecem

- Não há garantia contra banimento. O uso é por conta do usuário.
- Se a sessão for interrompida **e** o wrapper for removido das opções antes da limpeza, a Steam abrirá o jogo com arquivos na pasta. O app deve avisar para não remover a opção com sessão pendente.
- Atualizações podem mudar o iniciador ou impedir a abertura sem EAC. O wrapper falha fechado.

## 9. Ordem e regras de implementação

1. Fase 1: concluída, sem commit.
2. Fase 2: concluída, sem commit. Falta conferir no app gráfico.
3. Fase 3, parte 1 (estado, limpeza e testes de interrupção): concluída, sem commit. Parte 2 (`offline-recover`, prepare, wrapper, CLI e UI): código concluído e revisado em 26/12/2026, sem commit. Pendências:
   - `d3d12.dll` recompilada em 26/12/2026 com GCC 16.2.0 (contêiner Arch), SHA-256 `c859355c350ab6a576b528cdc97a2331de89f9b2bcd87f4d380a1bcc9651d7f7`, com as mesmas exportações da original. Num prefixo Wine descartável (GE-Proton10-34, vkd3d-proton, RADV), com `start_protected_game.exe` ao lado, gravou uma pipeline com o nonce certo e nada com nonce errado.
4. Teste manual com o usuário (Steam offline).
   - Lords of the Fallen, 26/12/2026: concluído. 9 min de jogo, 17.433 pipelines, nenhum processo do EAC no monitor, sessão encerrada sozinha e nenhum arquivo do Shaderless na pasta; só `LOTF2/.sentry-native` (do próprio jogo) mudou. O Streamline não impediu a gravação.
   - Abertura normal pelo mesmo wrapper, sem pedido: abriu com o EAC e com a pasta intacta.
   - Nightreign, 26/12/2026: concluído. 5 min de jogo; a limpeza terminou cerca de 3 s depois de o jogo fechar.
5. Fase 4.
   - 6.8 (cache separado na NVIDIA): especificada em 27/12/2026. Fase 0 concluída no mesmo dia (sessões 1 e 2); falta só o teste sem o hook, que não bloqueia. Fase 1: código e testes concluídos em 27/12/2026 (item 1 num commit próprio, itens 2 a 10 em outro). Teste manual com o Nightreign concluído em 27/12/2026 (seção 6.8, 'Teste manual'). Falta o LOTF com volume maior.
   - 6.9 (hook do Proton na NVIDIA): especificada em 28/12/2026. Parte 1 (itens 1 a 10) implementada e revisada em 28/12/2026, num commit próprio, sem teste com o driver; a Fase 0 e o teste manual são no notebook; a Parte 2 depende da Fase 0.
   - 5.10 (Offline Record em jogos com EAC não testados): especificada em 27/12/2026. Implementar num commit próprio, depois do que já está no `main`. Teste manual: um jogo com EAC fora do catálogo instalado no notebook ou no desktop.

Uma fase por commit, sem `Co-Authored-By` e sem aspas duplas na mensagem. Manter mínimas as mudanças em `upstream/`. Parar e devolver a dúvida se algum fato da seção 2 não se confirmar ou se for preciso instalar arquivos na pasta do jogo por outro caminho que não o wrapper.
