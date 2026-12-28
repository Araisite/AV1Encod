<p align="center">
  <img src="Assets/app.ico" width="72" alt="">
</p>

<h1 align="center">AV1 Encod</h1>

<p align="center">
  Réencodez vos films et vos séries en <b>AV1</b> en quelques clics, sans perdre le HDR, le Dolby Vision, les pistes audio ni les sous-titres.<br>
  <a href="https://github.com/Araisite/AV1Encod/releases/latest/download/AV1Encod.msi"><b>⬇ Installateur (AV1Encod.msi)</b></a>
  · <a href="https://github.com/Araisite/AV1Encod/releases/latest/download/AV1Encod.exe">version portable (AV1Encod.exe)</a><br>
  Windows 10 / 11 (64 bits) · gratuit et libre (GPL-3.0)
  · <a href="#code-signing-policy">Code signing policy</a>
</p>

<p align="center"><img src="docs/main.png" width="820" alt="Fenêtre principale d'AV1 Encod"></p>

---

## Sommaire

- [Ce que fait l'application](#ce-que-fait-lapplication)
- [Installation](#installation)
- [Utilisation](#utilisation)
- [Mises à jour](#mises-à-jour)
- [Questions fréquentes](#questions-fréquentes)
- [Confidentialité](#confidentialité)
- [Code signing policy](#code-signing-policy)
- [Pour les développeurs](#pour-les-développeurs)
- [Licence](#licence)

## Ce que fait l'application

AV1 Encod est une interface pour [HandBrake](https://handbrake.fr) (en ligne de commande). Elle remplace une commande du genre :

```
HandBrakeCLI -i "film.mkv" -o "film.AV1.mkv" -f av_mkv -e svt_av1_10bit --encoder-preset 6 -q 28 --crop 0:0:0:0 --all-audio -E copy --all-subtitles
```

…par un glisser-déposer, et **vérifie le fichier avant et après l'encodage**.

- **Films et séries** : glissez un fichier, plusieurs fichiers ou le dossier d'une série (les sous-dossiers « Saison 01 », « Saison 02 »… sont parcourus, les *samples* ignorés). Les épisodes sont encodés les uns après les autres.
- **Analyse de la source** avant de lancer : fichier lisible et non verrouillé (téléchargement terminé ?), durée, débit, HDR10 / HDR10+ / Dolby Vision, pistes audio et sous-titres, intégrité (décodage de 5 extraits répartis dans le film), espace disque…
- **Choix de l'encodeur** parmi ceux réellement disponibles sur le PC : SVT-AV1 (processeur), NVENC (carte NVIDIA), QuickSync (Intel), AMF (AMD), x265, x264…
- **Choix des pistes** : garder toutes les pistes audio / sous-titres, ou seulement certaines (par langue en un clic), et appliquer le même choix à toute la saison.
- **Conservation** du HDR, du Dolby Vision (profil 8.1 → AV1 10.1) et du HDR10+ avec SVT-AV1 10 bits ; audio copié sans perte ; chapitres ; sous-titre « forcé » gardé par défaut.
- **Vérification du résultat** : codec, durée identique, HDR / Dolby Vision présents, nombre de pistes, gain de place.
- **Notifications** (facultatives) sur **Discord** (webhook) et / ou par **e-mail** (SMTP2GO) après chaque fichier encodé : chemin de destination, tailles avant / après, place gagnée, durée et vitesse d'encodage, réglages, HDR / Dolby Vision et pistes gardés ; en cas d'échec, le chemin de la source et du journal.
- **Reprise** : un épisode déjà encodé est ignoré, on peut arrêter et reprendre une saison plus tard.
- **Historique et statistiques** : chaque encodage est enregistré (tailles avant / après, gain, temps, vitesse, HDR conservé…), avec le total d'espace économisé, filtres et export CSV.
- **Noms compatibles Radarr / Sonarr** (option) : `Mon Film (2026) {tmdb-123456} [FR+EN][MULTi VFF][WEBDL-2160p][EAC3 Atmos 5.1][DV HDR10][AV1]-GROUPE.mkv`, pour que Radarr reconnaisse la source, les langues et le HDR du fichier encodé.
- Nom de sortie court automatique, à côté de la source : `Mon.Film.2026.MULTi.2160p.HDR.DV.WEB-DL.H265-GROUPE.mkv` → `Mon.Film.2026.AV1.mkv`, `Ma.Serie.S01E03.MULTi.1080p.WEB.H264-GROUPE.mkv` → `Ma.Serie.S01E03.AV1.mkv`.

## Installation

1. **Téléchargez l'une des deux versions** (page des versions : [Releases](https://github.com/Araisite/AV1Encod/releases)) — pas besoin d'installer .NET dans les deux cas :
   - **[`AV1Encod.msi`](https://github.com/Araisite/AV1Encod/releases/latest/download/AV1Encod.msi)** (recommandé) : installateur classique. Double-cliquez dessus, acceptez la licence puis la demande de Windows (droits administrateur) : AV1 Encod est installé dans `C:\Program Files\AV1 Encod`, avec un raccourci dans le menu Démarrer et sur le bureau.
   - **[`AV1Encod.exe`](https://github.com/Araisite/AV1Encod/releases/latest/download/AV1Encod.exe)** (portable) : un fichier unique, sans installation. Rangez-le où vous voulez, par exemple dans `Documents\AV1 Encod\`, et créez un raccourci sur le bureau (clic droit → *Envoyer vers* → *Bureau*).

2. **Premier lancement : avertissement de Windows.** Tant que les fichiers ne sont pas signés (voir [Code signing policy](#code-signing-policy)), Windows affiche :

   > *Windows a protégé votre ordinateur*

   Cliquez sur **Informations complémentaires** puis **Exécuter quand même**. Cet avertissement n'apparaît qu'une fois. Si l'antivirus supprime le fichier, voir [Questions fréquentes](#questions-fréquentes).

3. **Installation des outils.** Au premier lancement, AV1 Encod propose d'installer automatiquement les deux outils gratuits dont il a besoin :
   - **HandBrake CLI** — l'encodage ;
   - **FFmpeg** — l'analyse des fichiers.

   Répondez **Oui** : l'installation passe par *winget* (intégré à Windows 10/11), ne demande pas de droits administrateur et prend 1 à 3 minutes.

   <details>
   <summary>Installer les outils à la main (si winget n'est pas disponible)</summary>

   Dans un terminal :

   ```
   winget install HandBrake.HandBrake.CLI
   winget install Gyan.FFmpeg
   ```

   Ou téléchargez [HandBrake CLI](https://handbrake.fr/downloads2.php) et [FFmpeg](https://www.gyan.dev/ffmpeg/builds/), puis placez `HandBrakeCLI.exe`, `ffprobe.exe` et `ffmpeg.exe` dans le même dossier que `AV1Encod.exe` (ou dans un sous-dossier `tools`).
   </details>

4. **Mises à jour automatiques ?** AV1 Encod vous demande ensuite s'il peut vérifier les nouvelles versions à chaque démarrage. Rien n'est envoyé sur internet sans votre accord (voir [Confidentialité](#confidentialité)).

C'est tout.

**Désinstaller** :

1. version installée : **Paramètres Windows → Applications → AV1 Encod → Désinstaller** ; version portable : supprimer `AV1Encod.exe`. Dans les deux cas, supprimer aussi le dossier `%APPDATA%\AV1Encod` (réglages, historique et journaux) si vous ne comptez pas réinstaller ;
2. si vous n'en avez plus besoin, désinstaller aussi les outils : `winget uninstall HandBrake.HandBrake.CLI` et `winget uninstall Gyan.FFmpeg`.

## Utilisation

1. **Ajoutez des vidéos** : glissez-les sur la fenêtre (ou boutons *+ Fichiers…* / *+ Dossier (série)…*). Chaque fichier est analysé tout de suite ; cliquez sur une ligne pour voir son rapport détaillé en bas.
2. **Réglez l'encodage** : chaque fichier a **ses propres réglages** (colonne *Encodage* de la file). La section Encodage montre ceux du fichier sélectionné ; sélectionnez-en plusieurs (Ctrl / Maj + clic) pour les modifier ensemble, ou cliquez sur **Appliquer à toute la file**. Les fichiers ajoutés ensuite reçoivent les derniers réglages choisis. Les options du bas (vérification approfondie, priorité basse, écrasement, estimation du gain) restent communes à toute la file.
   - **Encodeur** : `AV1 10-bit · SVT-AV1 (CPU)` par défaut, le meilleur rapport qualité / taille, qui garde le Dolby Vision. Les encodeurs de carte graphique (NVENC…) sont bien plus rapides mais un peu moins efficaces, et **perdent le Dolby Vision** (le HDR10 reste).
   - **Preset** : plus le nombre est petit, plus c'est lent et efficace. `6` est un bon compromis.
   - **Qualité (CRF)** : plus c'est bas, meilleure est l'image et plus le fichier est gros. `28` convient bien à la 4K, essayez `24`–`26` en 1080p.
   - **Résolution** : *Garder la source*, *1080p max* ou *720p max*. Les vidéos plus grandes sont réduites en gardant les proportions, le HDR et le Dolby Vision. Idéal pour les vieux films vendus en « 4K » qui ne sont que des agrandissements bruités : encodés en 4K, ils peuvent même finir **plus gros** que la source ; en 1080p, ils perdent 75 à 90 % de leur taille sans différence visible.
   - **Estimer le gain avant d'encoder** (activé, seuil 15 %) : AV1 Encod encode d'abord 3 extraits de 10 s avec les mêmes réglages (20 s à 1 min en 4K) pour prédire la taille finale. Si le gain prévu est sous le seuil, le fichier est ignoré dans une file d'attente, ou on vous demande quoi faire s'il est seul, avec un conseil (1080p max, CRF plus élevé). Testé sur deux films : estimation +26 % pour un réel +19 %, et −90 % pour un réel −90 %.
3. **Pistes** : bouton **Choisir les pistes…** (ou double-clic sur un fichier de la file) pour ne garder que certaines langues. Le choix ne vaut que pour ce fichier ; cochez *Appliquer aussi aux autres fichiers* pour le reporter (case cochée d'office pour les épisodes d'une même série).

   <img src="docs/pistes.png" width="720" alt="Fenêtre de choix des pistes">

4. **▶ Lancer l'encodage.** Une confirmation résume ce qui va être fait. Pendant l'encodage : progression par fichier et globale (aussi dans la barre des tâches), le PC ne se met pas en veille. *Annuler* propose d'arrêter tout de suite ou après le fichier en cours.

Le fichier encodé est créé **à côté de la source** ; le champ *Destination* permet de le changer pour le fichier sélectionné.

### Nommage des fichiers (Radarr / Sonarr)

Par défaut, le nom est court : `Mon.Film.2026.AV1.mkv`. Dans **⚙ Paramètres → Nommage des fichiers encodés**, choisissez **Format Radarr / Sonarr** pour utiliser la même syntaxe que leurs réglages de renommage, avec un aperçu en direct. Formats par défaut :

```
Films  : {Movie CleanTitle} {(Release Year)} {tmdb-{TmdbId}} - {edition-{Edition Tags}} {[MediaInfo AudioLanguages]}{[Custom Formats]}{[Quality Full]}{[MediaInfo AudioCodec}{ MediaInfo AudioChannels]}{[MediaInfo VideoDynamicRangeType]}{[MediaInfo VideoCodec]}{-Release Group}
Séries : {Series TitleYear} - S{season:00}E{episode:00} - {Episode CleanTitle:90} {[Custom Formats]}{[Quality Full]}{[Mediainfo AudioCodec}{ Mediainfo AudioChannels]}{[MediaInfo VideoDynamicRangeType]}{[Mediainfo VideoCodec]}{-Release Group}
Animes : {Series TitleYear} - S{season:00}E{episode:00} - {absolute:000} - {Episode CleanTitle:90} {[Custom Formats]}{[Quality Full]}{[Mediainfo AudioCodec}{ Mediainfo AudioChannels]}{MediaInfo AudioLanguages}{[MediaInfo VideoDynamicRangeType]}[{Mediainfo VideoCodec }{MediaInfo VideoBitDepth}bit]{-Release Group}
```

Exemples :

```
Mon Film (2026) {tmdb-123456} [FR+EN][MULTi VFF][WEBDL-2160p][EAC3 Atmos 5.1][DV HDR10][AV1]-GROUPE.mkv
The Last of Us (2023) - S02E03 - The Path [AMZN][WEBDL-1080p][EAC3 5.1][AV1]-FLUX.mkv
Frieren - Beyond Journey's End (2023) - S01E12 - 012 - A Real Hero [1080p][AAC 5.1][JA+EN][AV1 10bit]-SubsPlease.mkv
```

Les jetons suivent les règles de Radarr / Sonarr et des [guides TRaSH](https://trash-guides.info/) :

- un bloc `{…}` disparaît avec son texte autour (crochets, parenthèses, tiret) quand l'information manque, et `{tmdb-{TmdbId}}` donne `{tmdb-123}` ;
- `{MediaInfo AudioLanguages}` met lui-même les crochets (`[FR+EN]`) et n'affiche rien si la seule langue est l'anglais ; `{MediaInfo AudioLanguagesAll}` l'affiche toujours ; filtres `:FR+EN` / `:-EN` ;
- `{Episode CleanTitle:90}` coupe le titre à 90 caractères ; multi-épisodes en *Prefixed Range* (`S01E01-E03`, `001-003`) ;
- variantes de titre : `{Series TitleYear}`, `{Series CleanTitleYear}`, `{Series TitleWithoutYear}`, `{Movie TitleThe}`… ; séparateur au choix (`{Series.CleanTitleYear}` → points) ;
- deux-points remplacés « intelligemment » (`Titre: Sous-titre` → `Titre - Sous-titre`).

Le modèle **anime** est utilisé pour les releases au format `[Groupe] Titre - 12 (1080p)` et pour les séries classées *Anime* sur TVmaze ; le modèle **séries** pour tout fichier avec `SxxEyy`.

| Jetons | Source |
|---|---|
| Titre, année, `{TmdbId}`, édition, `{Quality Full}` (WEBDL / WEBRip / Bluray / Remux, Proper, v2), groupe, n° de saison / d'épisode / absolu, titre d'épisode s'il est dans le nom | nom du fichier source (scène, Sonarr ou fansub ; dossier Radarr pour `{tmdb-…}`) |
| `{Custom Formats}` | balises que les custom formats repèrent d'habitude dans le nom : plateforme (AMZN, NF, ATVP…), langue (MULTi, VFF, VOSTFR…), HDLight… AV1 Encod ne peut pas lire les custom formats de votre Radarr |
| Langues audio / sous-titres, codec et canaux audio, résolution | analyse de la source (pistes gardées) |
| `{MediaInfo VideoCodec}`, `{MediaInfo VideoBitDepth}`, `{MediaInfo VideoDynamicRangeType}` | fichier **encodé** : `AV1`, `10`, et `DV HDR10` seulement si l'encodeur conserve le Dolby Vision |
| Titre d'épisode, année de la série, numéro absolu, `{TvdbId}` | **TVmaze**, si vous cochez *Chercher les infos des séries sur TVmaze* (désactivé par défaut) |

### Historique

Le bouton **Historique** (en haut à droite) liste tous les encodages terminés, réussis ou non : date, fichier, encodeur et réglages, tailles avant / après, gain, temps d'encodage, images par seconde, HDR / Dolby Vision du fichier produit. En haut, les totaux sur la période filtrée : nombre d'encodages, **espace économisé**, réduction moyenne, temps total. Export en CSV pour Excel. Les fichiers déjà produits sont reconnus et ignorés quand on ré-ajoute un dossier.

## Mises à jour

Si vous l'avez accepté au premier lancement, AV1 Encod vérifie au démarrage s'il existe une nouvelle version et affiche un bandeau **Mettre à jour** : la version portable télécharge le nouvel exe, se remplace et redémarre toute seule ; la version installée télécharge le nouvel installateur et le lance (acceptez la demande de Windows, la nouvelle version démarre à la fin). On peut aussi vérifier à la main dans **⚙ Paramètres → Mises à jour** (et y activer ou désactiver la vérification automatique).

Dès que les versions sont signées, une mise à jour qui ne serait pas signée par le même éditeur est **refusée**.

<img src="docs/parametres.png" width="440" alt="Fenêtre des paramètres">

## Questions fréquentes

**L'encodage est lent.** C'est normal avec SVT-AV1 en 4K (souvent 10 à 30 images/s selon le processeur, soit plusieurs heures pour un film). Pour aller plus vite : preset plus élevé (`8`, `10`) ou encodeur NVENC si vous avez une carte NVIDIA récente (RTX 40xx et plus) — au prix du Dolby Vision.

**« Déjà encodé » sur un fichier.** Le fichier de sortie existe déjà. Supprimez-le, ou cochez *Écraser les fichiers déjà encodés*.

**Avertissement « durée très courte » ou « débit très faible ».** Le fichier est peut-être un *sample* ou un téléchargement incomplet : vérifiez avant d'encoder.

**Mon antivirus bloque l'exe.** Faux positif fréquent sur les applications récentes et non signées, surtout les exe « tout-en-un » qui se décompressent au lancement comme la version portable. Les fichiers sont construits automatiquement par GitHub à partir du code de ce dépôt (voir l'onglet *Actions*). Dans l'ordre :

1. essayez l'**installateur `AV1Encod.msi`** : l'application y est en fichiers séparés, ce qui déclenche beaucoup moins les antivirus ;
2. si Microsoft Defender le supprime quand même, signalez le faux positif à Microsoft : [formulaire de soumission](https://www.microsoft.com/wdsi/filesubmission) (« Software developer » ou « Home customer », fichier + « Incorrectly detected as malware ») — la détection est en général retirée en quelques jours pour tout le monde ;
3. sur un PC où le **Contrôle intelligent des applications** (*Smart App Control*, Windows 11) est activé, aucun fichier non signé ne peut être lancé, exe comme MSI : il faudra attendre les versions signées.

**Où sont les journaux ?** `%APPDATA%\AV1Encod\logs` (un fichier par encodage), accessibles aussi depuis le bouton *Journal* ou *⚙ Paramètres*.

**Un problème, une idée ?** [Ouvrez une *issue*](https://github.com/Araisite/AV1Encod/issues) en joignant le rapport (bouton *Copier le rapport*) et le journal.

## Confidentialité

This program will not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it.

Concrètement, AV1 Encod ne contient aucune télémétrie ni statistique d'utilisation. Il n'accède à internet que dans ces cas, tous déclenchés par vous :

| Quand | Vers | Ce qui est envoyé |
|---|---|---|
| Vérification des mises à jour (au démarrage si vous l'avez accepté, ou bouton *Rechercher une mise à jour*) | API GitHub (`api.github.com`) | une requête HTTP standard (adresse IP, version d'AV1 Encod dans l'en-tête *User-Agent*) |
| Bouton *Mettre à jour* | GitHub (téléchargement de l'exe ou du MSI) | idem |
| Installation des outils (si vous acceptez) | winget / dépôts de paquets Microsoft, puis sites de HandBrake et FFmpeg | requêtes de téléchargement de winget |
| Recherche des infos de séries (option *Chercher les infos des séries sur TVmaze*, désactivée par défaut) | API TVmaze (`api.tvmaze.com`) | le **nom de la série** tiré du nom de fichier, une fois par série |
| Notifications de fin d'encodage (⚙ Paramètres → *Notifications*, désactivées par défaut) | **votre** webhook Discord (`discord.com`) et / ou l'API SMTP2GO (`api.smtp2go.com`) | les **noms des fichiers**, le **chemin de destination** et les statistiques de l'encodage (tailles, gain, durée, vitesse, réglages) ; pour l'e-mail, votre clé d'API et les adresses saisies |

Vos vidéos et les rapports d'analyse restent sur votre PC ; les noms de fichiers n'en sortent que si vous activez les notifications. L'adresse du webhook et la clé d'API SMTP2GO sont enregistrées chiffrées pour votre compte (Windows : DPAPI ; macOS : AES, avec une clé dans un fichier que seul votre compte peut lire). Politiques des services tiers : [GitHub](https://docs.github.com/site-policy/privacy-policies/github-general-privacy-statement), [Microsoft (winget)](https://privacy.microsoft.com/privacystatement), [TVmaze](https://www.tvmaze.com/site/privacy), [Discord](https://discord.com/privacy), [SMTP2GO](https://www.smtp2go.com/privacy/).

## Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org)

> Demande en cours auprès de SignPath Foundation : les versions publiées avant son acceptation (dont la 1.0.0) ne sont pas signées. La page de chaque [version](https://github.com/Araisite/AV1Encod/releases) indique si son exe est signé.

Rôles de l'équipe :

- Committers and reviewers : [Araisite](https://github.com/Araisite)
- Approvers : [Araisite](https://github.com/Araisite)

Chaque exe signé est construit par [GitHub Actions](https://github.com/Araisite/AV1Encod/actions) à partir du code de ce dépôt, puis chaque signature est approuvée manuellement. Confidentialité : voir [ci-dessus](#confidentialité). Procédure détaillée : [docs/signpath.md](docs/signpath.md).

## Pour les développeurs

Prérequis : [.NET 10 SDK](https://dotnet.microsoft.com/download), Windows (la version macOS est décrite plus bas).

```powershell
dotnet run                    # lancer en développement
.\build.ps1                   # exe portable dans .\dist\AV1Encod.exe
.\build.ps1 -Msi              # + installateur dans .\dist\AV1Encod.msi (WiX, téléchargé automatiquement par NuGet)
```

Organisation du code :

| Fichier | Rôle |
|---|---|
| `Core/MainController.cs` | déroulé commun Windows / macOS : file d'attente, analyse, estimation, encodage, vérification |
| `MainWindow.xaml(.cs)` | fenêtre principale Windows (affichage ; le déroulé est dans `Core/`) |
| `TrackPickerWindow.xaml(.cs)` | fenêtre de choix des pistes |
| `SettingsWindow.xaml(.cs)` | paramètres : mises à jour, outils, à propos |
| `Services/SourceAnalyzer.cs` | analyse de la source (ffprobe / ffmpeg) |
| `Services/HandBrake.cs` | détection des encodeurs et presets de HandBrakeCLI |
| `Services/EncodeOptions.cs` | construction de la ligne de commande HandBrakeCLI |
| `Services/OutputVerifier.cs` | vérification du fichier produit |
| `Services/Updater.cs` | mises à jour via les Releases GitHub (exe portable ou MSI ; image disque sur Mac : `Updater.Mac.cs`) |
| `Services/ToolInstaller.cs` | installation de HandBrakeCLI / FFmpeg avec winget (Windows) ou Homebrew (macOS) |
| `mac/` | version macOS (Avalonia) : fenêtres `*.axaml`, `build.sh` (paquet .app + .dmg) |
| `installer/` | installateur MSI ([WiX](https://wixtoolset.org)) ; son `UpgradeCode` ne doit jamais changer |

### Version macOS (aperçu)

Le dossier `mac/` contient une version macOS construite avec [Avalonia](https://avaloniaui.net) : même moteur
(`Core/`, `Services/`, `Models/` et traductions `Resources/*.json` partagés), seule l'interface change. Elle utilise SVT-AV1 et,
sur Mac, les encodeurs VideoToolbox d'Apple (H.265 / H.264 matériels) ; HandBrakeCLI et FFmpeg s'installent avec
[Homebrew](https://brew.sh) (`brew install handbrake ffmpeg`, proposé au premier lancement).

Prérequis : macOS 14 ou plus récent, .NET 10 SDK (`brew install dotnet@10`).

```bash
dotnet run --project mac                  # lancer en développement
./mac/build.sh 1.7.1                      # dist/mac/AV1Encod-mac-arm64.dmg (Apple Silicon) et -x64.dmg (Intel)
```

Sur un Mac Apple Silicon, installez toujours `AV1Encod-mac-arm64.dmg` : la version Intel y tourne via Rosetta, que
macOS annonce comme bientôt retiré (d'où l'avertissement « ne sera plus compatible avec les futures versions »).
Lancée ainsi par erreur, elle le signale et sa mise à jour automatique installe la version Apple Silicon.

Sans certificat Apple Developer ID, l'appli est signée « ad hoc » : au premier lancement, macOS la bloque ; ouvrez
*Réglages Système → Confidentialité et sécurité* puis **Ouvrir quand même**. Avec un certificat, `build.sh` signe et
notarise (variables `MAC_SIGN_IDENTITY` et `MAC_NOTARY_PROFILE`, voir l'en-tête du script ; secrets équivalents
pour la CI dans `.github/workflows/release.yml`). Mises à jour : l'appli télécharge l'image disque de la nouvelle
version, vérifie sa signature, remplace le paquet `.app` et se relance (si elle est dans un dossier modifiable, comme
Applications ; sinon elle ouvre la page de téléchargement).

**Publier une nouvelle version** : poussez un tag, GitHub Actions construit l'exe, le MSI et les images disque macOS, et crée la Release ; les applications installées la proposent ensuite d'elles-mêmes.

```powershell
git tag v1.1.0
git push origin v1.1.0
```

## Licence

Copyright © 2026 Araisite.

AV1 Encod est un logiciel libre : vous pouvez le redistribuer et/ou le modifier selon les termes de la [GNU General Public License](LICENSE) publiée par la Free Software Foundation, version 3 ou (à votre choix) toute version ultérieure. Il est distribué dans l'espoir d'être utile, mais **sans aucune garantie**. La version 1.0.0 avait été publiée sous licence MIT.

Il n'intègre aucun encodeur : il pilote des outils installés séparément, chacun sous sa propre licence — [HandBrake](https://handbrake.fr) (GPL-2.0), [FFmpeg](https://ffmpeg.org) (LGPL-2.1 / GPL), SVT-AV1 (BSD-3-Clause-Clear), x265 (GPL-2.0). Dolby Vision et Dolby Atmos sont des marques de Dolby Laboratories.
