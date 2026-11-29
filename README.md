# mysamsung Manager

App do PC (WPF / .NET 8) que gere a app [mysamsung](https://github.com/xjpmauricio/mysamsung) da TV Samsung.

- Cola um link (YouTube, ficheiro de vídeo, outro site) e envia-o para a TV; obtém o nome e a imagem de pré-visualização.
- Mostra os mesmos tiles que a TV: **▶ / Ver na TV** abre o vídeo na TV (e a app, se estiver fechada); apagar também apaga na TV.
- Servidor HTTP na porta **8790** para a app da TV:
  - `GET /api/links` — lista (+ pedido de "play" do PC)
  - `POST /api/links/{id}/delete` — apagar a partir da TV
  - `GET /player/youtube?v=ID` — leitor do YouTube (IFrame API) com uma origem http válida
  - `GET /stream/{id}.m3u8?t=…&s=…` — conversão em tempo real (HLS H.264) de formatos que a TV não lê (ex.: AV1),
    com NVDEC + NVENC; saltar recomeça a conversão no ponto pedido
  - `GET /api/tvinfo` — espaço livre da TV
- Abre a app na TV pela API remota da Samsung (da 1.ª vez a TV pede "Permitir").

## Compilar

Copiar `ffmpeg.exe` (não está no git) para `tools\` e depois:

```
dotnet build -c Release
```

Ou duplo clique em `Executar.cmd` (compila e abre). Dados em `%APPDATA%\MySamsungManager`, log em `%LOCALAPPDATA%\MySamsungManager\log.txt`.
