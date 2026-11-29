# mysamsung Manager

App do PC (WPF / .NET 8) que gere a app [mysamsung](https://github.com/xjpmauricio/mysamsung) da TV Samsung.

- Cola o link de um vídeo (.mp4, .mkv, .m3u8…) e envia-o para a TV; YouTube e páginas web são recusados.
- Prepara um MP4 que a TV lê (cópia sem perda, ou conversão H.264 com NVDEC+NVENC para formatos como AV1),
  com barra de progresso; a TV descarrega-o para a pen USB e depois o PC apaga a sua cópia.
- Tiles iguais aos da TV, com imagem tirada a ~15% do vídeo, tamanho e estado; espaço da pen da TV no canto;
  **Ver na TV** abre o vídeo na TV; apagar (com confirmação) também apaga da pen.
- Servidor HTTP na porta **8790** para a app da TV:
  - `GET /api/links` — lista (+ pedido de "play" do PC)
  - `POST /api/links/{id}/delete` — apagar a partir da TV
  - `GET /files/{id}.mp4` — o MP4 preparado (suporta Range)
  - `GET /thumbs/{id}.jpg` — imagem do tile
  - `GET /api/progress`, `/api/tvinfo`, `/api/log` — progresso da receção, espaço da pen, diagnóstico
- Abre a app na TV pela API remota da Samsung (da 1.ª vez a TV pede "Permitir").
## Compilar

Copiar `ffmpeg.exe` (não está no git) para `tools\` e depois:

```
dotnet build -c Release
```

Ou duplo clique em `Executar.cmd` (compila e abre). Dados em `%APPDATA%\MySamsungManager`, log em `%LOCALAPPDATA%\MySamsungManager\log.txt`.
