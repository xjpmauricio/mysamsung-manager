# mysamsung Manager

App do PC (WPF / .NET 8) que gere a app [mysamsung](https://github.com/xjpmauricio/mysamsung) da TV Samsung.

- Dois separadores: **Link** (cola o link de um vídeo .mp4, .mkv, .m3u8…; YouTube e páginas web são recusados) e
  **Vídeos do PC** (vários de uma vez: botão, arrastar ficheiros ou pastas, ou `MySamsungManager.exe filme.mkv [--send]`).
  Cada vídeo mostra o tamanho que vai ocupar e o que lhe vai acontecer; a barra da pen soma o já ocupado, o que está na
  fila e a seleção — se não couber, o envio fica bloqueado com o que falta. Vídeos com mais de 2 GB vão em partes (a TV não grava ficheiros maiores), cortadas sem perda; o leitor da TV junta-as num só filme.
- **Pasta na TV**: escolhe onde os vídeos enviados ficam na app da TV — no início ou numa pasta que já exista (também
  as com PIN, sem pedir o PIN). A TV põe-nos lá logo, mesmo antes de chegarem.
- Ficheiros do PC .mkv/.mp4/.mov que a TV lê (H.264 8 bits, HEVC, VP9; AAC, AC3, E-AC3, MP3) vão **tal como estão** (sem cópia);
  os outros passam a MP4 (vídeo copiado, ou H.264 se for preciso; áudio DTS/TrueHD/… em AAC).
- Todas as faixas de áudio vão para a TV; as legendas vêm dos .srt ao lado do filme (mesmo nome, `Filme.pt.srt`, pasta `Subs`,
  título parecido; língua detetada pelo conteúdo; .srt com várias línguas separado) e das faixas de texto do ficheiro —
  mesmo código do TV Player (`Languages.cs`, `Subtitles.cs`, `SrtLanguageSplitter.cs`, `MediaProbe.cs`). Legendas de imagem (PGS) não.
- Prepara um MP4 que a TV lê (cópia sem perda, ou conversão H.264 com NVDEC+NVENC para formatos como AV1),
  com barra de progresso; a TV descarrega-o para a pen USB e depois o PC apaga a sua cópia.
- Tiles iguais aos da TV, com imagem tirada a ~15% do vídeo, tamanho e estado; espaço da pen da TV no canto;
  **Ver na TV** abre o vídeo na TV; apagar (com confirmação) também apaga da pen.
- Servidor HTTP na porta **8790** para a app da TV:
  - `GET /api/links` — lista (+ pedido de "play" do PC)
  - `POST /api/links/{id}/delete` — apagar a partir da TV
  - `GET /files/{id}.mp4` (ou `.mkv`) — o vídeo preparado (suporta Range); `GET /files/{id}.s{N}.srt` — legendas UTF-8
  - `GET /thumbs/{id}.jpg` — imagem do tile
  - `GET /api/progress`, `/api/tvinfo`, `/api/log` — progresso da receção, espaço da pen, diagnóstico
- Imagens dos filmes da pasta **Movies** do disco da TV (`DiskThumbs.cs`): o PC pede à TV só os bocados necessários
  (`reads` no `/api/links`, a TV manda-os em `POST /api/diskbytes`), reconstrói o ficheiro com o resto a zeros e tira um
  keyframe com o ffmpeg; ficam em `%LOCALAPPDATA%\MySamsungManager\diskthumbs` e a TV copia-as para a pen
  (`GET /diskthumbs/{id}.jpg`, lista em `diskThumbs` no `/api/links`).
- Separador **Como na TV** (barra de título): o ecrã da app da TV para o rato — pastas com PIN (pedido sempre que se
  entra; a pasta volta a trancar ao mudar de separador ou minimizar), playlists, seleção / selecionar todos, mover,
  remover da pasta, espaço e duração de cada pasta.
  As mudanças vão para a TV como "ops" (`TvLibrary.cs`) e ficam na pen; com a app da TV fechada ficam à espera.
  - `POST /api/library` — estado que a TV manda (pastas, playlists, vídeos, o que está a dar); `ops` e `lib` no `/api/links`
- **Leitor da TV no PC** (`RemotePlayer`): enquanto a TV dá um vídeo, uma barra no fundo da janela (nos dois
  separadores; a grelha continua à vista) com imagem, título, linha do tempo e ⟲10 · ▶/❚❚ · 10⟳ · ■. Clicar nela abre o
  leitor em grande com os mesmos botões do leitor da TV: som, legendas, idioma do áudio e rácio (os mesmos menus).
  Esc, *Voltar aos filmes* ou clicar fora voltam à barra sem parar o vídeo; *Fechar na TV* fecha o leitor na TV.
  Com o leitor aberto, a TV troca estado e botões com o PC de ~0,5 em 0,5 s (`POST /api/player`, `TvRemote.cs`).
- **Limpar lista** em *Vídeos enviados*: os que já estão na TV saem só desta lista (continuam na TV e em *Como na TV*);
  os que falharam saem; os que estão a caminho ficam.
- Separador **Downloads** (barra de título): cola vários links de filmes (um por linha) → *Verificar links* (tipo pelo
  conteúdo, tamanho, duração; páginas web, .m3u8 e links sem tamanho são recusados) → escolhe a **pasta na TV** →
  *Descarregar*. **Quem descarrega** escolhe-se por link (*Quem descarrega: TV · PC* para os links novos; cada link
  verificado tem o seu botão TV ⇄ PC; por omissão a TV):
  - **TV**: a TV descarrega diretamente para o disco USB (o PC pode ficar desligado); o PC só verifica os links e mostra o estado.
  - **PC** (`PcDownloads.cs`): o PC descarrega para `%LOCALAPPDATA%\MySamsungManager\downloads` (retoma de onde ia depois de
    faltar a rede ou de fechar o Manager; confirma o espaço no disco do PC), verifica o filme e passa-o para a TV, que o
    copia do PC (`GET /dl/{id}.{ext}`, com Range) para a pasta escolhida — num só ficheiro até 2 GB, em partes acima disso
    (vê-se como um filme só). Quando a TV o tem, a cópia do PC é apagada. O Manager tem de estar aberto.
  - Em ambos, o PC confirma o espaço livre no disco da TV (contando com os downloads já na fila).
  - Por download: barra, "x de y · %", velocidade, tempo que falta, parte atual; Pausar / Retomar / Tentar outra vez /
    Apagar (com confirmação, apaga o que já veio); *Pausar todos*, *Retomar todos*, *Limpar concluídos*.
  - MKV com mais de 2 GB (a TV não grava ficheiros maiores): o PC lê só o cabeçalho e o índice do link (HTTP Range) e
    planeia partes de ≤1,9 GB cortadas em keyframes (`MkvSplitter.cs`); cada parte leva um cabeçalho e um índice novos
    (`Filme.pt01.mkv`, `Filme.pt02.mkv`… + `Filme.mysamsung-parts.json`) e a TV mostra-o como um filme só.
  - Comandos do PC com seq (`TvDownloads.cs`, guardados em `%APPDATA%\MySamsungManager\downloads.json`): com a app da TV
    fechada ficam à espera. Opção *Abrir a app na TV para continuar*: quando a TV liga (PowerState "on", nunca em standby)
    e há downloads por acabar, o PC abre a app.
  - `POST /api/downloads` — a TV manda o estado (`ack`, espaço livre, downloads, botões carregados lá para downloads do PC
    em `pcCmds`) e recebe os comandos (`cmds`) e o estado dos downloads do PC (`pc`).
  - Teste sem um filme de vários GB: a variável de ambiente `MYSAMSUNG_DL_PART_MB` (≥30) baixa o tamanho das partes.
- Abre a app na TV pela API remota da Samsung (da 1.ª vez a TV pede "Permitir").
## Compilar

Copiar `ffmpeg.exe` (não está no git) para `tools\` e depois:

```
dotnet build -c Release
```

Ou duplo clique em `Executar.cmd` (compila e abre). Dados em `%APPDATA%\MySamsungManager`, log em `%LOCALAPPDATA%\MySamsungManager\log.txt`.
