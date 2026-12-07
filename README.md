# 321 Back Office

Back-office de bureau natif : une vraie fenêtre (pas de web), qui affiche un Business Profile, le persiste en JSON et peut charger le business d'une autre personne.

| Brique | Choix | Raison |
| -------------- | ----------------------------------------- | --------------------------------------------------- |
| Langage | **C# 12 / .NET 8** | un seul binaire à lancer, même code Linux et Windows |
| Interface | **Avalonia 11 (XAML)** | fenêtre native et widgets standards, multiplateforme |
| Build | **SDK .NET (`dotnet build`)** | aucun outil supplémentaire après le SDK |
| Persistance | **System.Text.Json** | JSON lisible, écriture atomique (`.tmp` puis renommage) |
| Communication | **MQTT 3.1.1 (QoS 0) via `TcpClient`** | pas de dépendance externe ; s'intègre à l'infra MQTT |
| Dialogues | boîtes maison (`dotnet/src/Ui/Dialogs.cs`) | Avalonia n'en fournit pas, aucun paquet NuGet en plus |
| Scripts | `run.sh` / `run.cmd` | compile et lance en une commande |

Avalonia est récupéré par NuGet au premier build : un accès réseau est nécessaire une fois, ensuite la compilation est hors ligne.

## Prérequis

| Outil | Linux / macOS | Windows |
| -------------------- | ------------------------------------- | ---------------------------------------- |
| SDK .NET 8 | [dotnet.microsoft.com](https://dotnet.microsoft.com/download) | [dotnet.microsoft.com](https://dotnet.microsoft.com/download) |
| Affichage | X11 ou Wayland | — |

Sous Linux, Avalonia a besoin des bibliothèques natives habituelles (`libx11`, `libice`, `libsm`, `libfontconfig`).

## Lancer

```bash
./run.sh                          # business par défaut (data/business.json)
./run.sh chemin/business.json     # un autre business
./run.sh --no-build               # relance l'interface sans recompiler
```

```bat
run.cmd                           :: Windows
```

Le script compile dans `dotnet/build/` puis lance l'application. `BUILD_DIR` permet de changer le dossier de sortie.

Sans les scripts :

```bash
dotnet build dotnet/BackOffice.csproj -c Release -o dotnet/build
dotnet dotnet/build/BackOffice.dll [business.json]
```

## Ligne de commande

| Commande | Effet |
| ------------------------------------ | --------------------------------------------------- |
| `BackOffice` | interface avec le business par défaut (`data/business.json`) |
| `BackOffice chemin/business.json` | interface avec un autre business |
| `BackOffice --dump fichier.json` | valide et affiche le JSON normalisé (code 1 si invalide) |
| `BackOffice --publish fichier.json` | publie le business sur le broker MQTT configuré |

Avec les scripts : `./run.sh --dump data/business.json`.

## Structure

```
dotnet/BackOffice.csproj     projet .NET (C# 12, net8.0) + paquets Avalonia
dotnet/Program.cs            point d'entrée + modes --dump / --publish
dotnet/App.axaml(.cs)        application Avalonia (thème sombre)
dotnet/src/Model/            BusinessProfile, Product, OpeningHours, Validation
dotnet/src/Io/               BusinessStore (JSON), ImageLoader, EnvFile (.env), BpKey (paire RSA)
dotnet/src/Mqtt/             MQTT 3.1.1 QoS 0 : MqttPublisher, MqttTimeSubscriber, MqttLogPublisher,
                             MqttCoopClient, Envelope (v2 signée), CoopDirectory (annuaire)
dotnet/src/Cli/              CliCommands (--dump / --publish)
dotnet/src/Ui/               MainWindow (XAML + code), Dialogues, lignes de liste
data/                        business.json (COM-0112) + exemple-business-externe.json + time.json (heure)
assets/                      logos 16:9 et images produits carrées
run.sh / run.cmd             build + lancement
```

## Modèle de données

### Business Profile (BP)

| Propriété | Type | Contrainte |
| --------- | ---------- | -------------------------------------------------------------- |
| `ID` | string | **obligatoire**, `^COM-[0-9]{4}$`, identifie le commerce sans ambiguïté |
| `Name` | string | **obligatoire**, nom public du commerce |
| `Logo` | image 16:9 | **obligatoire**, chemin relatif au JSON ou data URI base64 |
| `Special` | produit | **obligatoire**, produit phare (objet complet), doit faire partie des produits |

### Produit

| Propriété | Type | Contrainte |
| --------- | ---------- | -------------------------------------------------------------- |
| `ID` | string | **obligatoire**, `^PROD-[0-9]{4}$`, unique dans le business |
| `Name` | string | **obligatoire**, nom d'affichage |
| `Picture` | image carrée | chemin relatif au JSON ou data URI base64 |
| `Price` | nombre | prix unitaire **en francs** (24.50 CHF → `24.5`) ; stocké en centimes en interne |

Le prix est stocké en centimes dans le code (pour éviter les erreurs d'arrondi) et sérialisé en francs ; l'interface l'affiche en `24.50 CHF`.

### Format JSON

```json
{
    "ID": "COM-7777",
    "Name": "Aux Mille Miettes",
    "Logo": "data:image/webp;base64,UklGR...",
    "Special": {
        "ID": "PROD-7777",
        "Name": "Millefeuille",
        "Picture": "data:image/jpeg;base64,/9j/4AAQ...",
        "Price": 3.5
    }
}
```

- `Logo` et `Picture` acceptent un chemin relatif au JSON ou un data URI base64 ; l'enregistrement et l'export embarquent toujours les images en data URI base64.
- `Special` est le **produit phare complet** (objet), pas seulement son ID.
- `Products` n'est écrit **que s'il existe d'autres produits** que le produit phare, pour ne jamais perdre la liste du back-office.
- L'heure ne fait **pas** partie du business : elle est lue dans `data/time.json` (voir ci-dessous) et n'est jamais écrite dans le fichier du commerce.
- La lecture reste tolérante : clés `ID`/`id`, `Special` objet ou simple ID, `Price` en francs ou `priceCents` en centimes.

### Heure (`data/time.json`)

L'heure affichée ne vient **pas** du JSON du business : elle est lue dans un fichier séparé, `data/time.json` (ou le chemin de `BACKOFFICE_TIME_FILE`), au format :

```json
{ "UnixTimeStamp": 1794399763 }
```

`time.json` et les messages MQTT n'utilisent pas le même format :

| Source | Format |
| ------ | ------ |
| `time.json` (classique) | `{ "UnixTimeStamp": 1794399763 }` ou l'heure seule `1794399763` |
| message MQTT | **enveloppe du contrat UMDD** (`doc/contracts/envelope.schema.json`) |

Exemple de message MQTT, contrat `time` :

```json
{
    "v": 2,
    "id": "3f6c2a9e-8b41-4d7a-9c5e-1a2b3c4d5e6f",
    "from": "SERV-time",
    "to": "*",
    "ts": "2026-11-09T09:56:09Z",
    "type": "time",
    "payload": { "timestamp": 1794218169 },
    "sig": "base64…"
}
```

- Le message est **vérifié avant lecture** : enveloppe non v2, `from` absent de l'annuaire de la
  coopérative ou signature invalide ⇒ l'heure est ignorée et le motif s'affiche dans la barre d'état.
- L'heure affichée est **`payload.timestamp`** (secondes Unix) ; `ts` n'est que l'horodatage d'émission de l'enveloppe et n'est pas utilisé.
- `v` doit valoir `2` et `type` doit valoir `time` : une enveloppe de log (`type: "log"`) est ignorée.
- Un ancien message plat (`{ "UnixTimeStamp": … }`, nombre ou chaîne nus) est ignoré.

- L'interface l'affiche en heure locale `HH:mm:ss` dans la barre du haut, avec le timestamp brut, et **relit le fichier chaque seconde**.
- Le back-office ne modifie jamais ce fichier : c'est la source d'heure, pas une donnée du commerce.
- S'il est absent ou invalide, l'heure du PC est affichée (un avertissement le signale au chargement).

Si `BACKOFFICE_MQTT_TIME_TOPIC` est configuré, l'application s'abonne à ce topic : **chaque enveloppe de type `time` reçue met immédiatement l'heure à jour** et devient prioritaire sur `time.json`. Un message plat, d'un autre type ou dont `payload.timestamp` est illisible est simplement ignoré. L'heure continue ensuite d'avancer à partir du dernier timestamp reçu. La barre affiche alors `Heure : HH:mm:ss (MQTT)`.
- Un `time.json` placé à côté du business ouvert est prioritaire sur celui de `data/`.

Les chemins d'images sont **relatifs au fichier JSON** : un dossier `data/` + `assets/` reste donc portable d'une machine à l'autre. Si un chemin n'existe pas à côté du JSON, la version C# cherche le même chemin dans le dossier parent (ce qui fait fonctionner tel quel `data/business.json` pointant sur `assets/` à la racine du dépôt).

### Horaires d'ouverture

Le business porte ses horaires, éditables directement dans la fiche du commerce. Ils sont enregistrés dans le JSON sous la clé facultative `Hours` :

```json
"Hours": [
    { "Day": "Lundi", "Open": "06:30", "Close": "19:00" },
    { "Day": "Samedi", "Open": "07:00", "Close": "12:00" }
]
```

- Heures au format `HH:mm` (heure locale) ; un jour absent ou aux deux champs vides est fermé.
- La barre du haut affiche un badge `Ouvert jusqu'à HH:mm` ou `Fermé`, calculé sur **l'heure affichée** : le timestamp MQTT quand il est reçu, sinon `time.json`, sinon l'heure du PC.
- Une plage qui passe minuit (`18:00` → `02:00`) est gérée.
- Édition : une ligne par jour (lundi → dimanche) dans la fiche du commerce ; laisser les deux champs vides ferme le jour. Une saisie invalide est refusée.

## Fonctionnalités

- **Afficher son business** : logo 16:9, nom, ID, produit phare (image carrée, nom, prix), liste des produits, horaires d'ouverture et l'heure lue dans `data/time.json`.
- **Éditer** : nom, ID, logo, produit phare, ajout / modification / suppression de produits.
- **Enregistrer** (`Ctrl+S`) dans le fichier ouvert, puis **relire au démarrage** (le business `data/business.json` est chargé par défaut).
- **Afficher un autre BP** : bouton *Ouvrir un business…* ou argument en ligne de commande. Un exemple est fourni : `data/exemple-business-externe.json` (COM-0042, « Le Mille-Miettes »).
- **Exporter en un fichier** : les images sont intégrées en base64, ce qui donne **un seul `.json`** à envoyer par Discord.
- **Publier en MQTT** : bouton *Publier (MQTT)* ou mode CLI.
- **Journaliser ouvert / fermé** : chaque transition publie un log UMDD sur le topic des logs.
- Validation systématique : ID hors format, ID produit en double, produit phare inexistant, prix négatif, images manquantes (avertissement, pas blocage).

Au démarrage, l'interface charge `data/business.json` : **COM-0112 « DJ Dam's »**, produit phare **PROD-1109 « eclair au chocolat »**, l'heure venant de `data/time.json`. Le bouton *Mes données* rouvre ce même fichier ; un autre BP s'ouvre avec *Ouvrir un business…*, par exemple `data/exemple-business-externe.json` (**COM-0042 « Le Mille-Miettes »**, produit phare **PROD-0104 « Tarte aux myrtilles »**).

## Persistance

- Fichier affiché au démarrage : `data/business.json`, retrouvé en remontant depuis le binaire jusqu'à la racine du dépôt.
- Bouton *Mes données* : `data/business.json`.
- Surcharge : variable `BACKOFFICE_DATA_FILE=/chemin/vers/business.json` (utilisée au démarrage et par *Mes données*).
- Heure : `data/time.json`, relu chaque minute et jamais réécrit ; surcharge `BACKOFFICE_TIME_FILE=/chemin/vers/time.json`.
- Écriture atomique (fichier temporaire puis renommage) : en cas d'arrêt brutal, l'ancien fichier reste intact.

## Échanger un business (Discord)

1. Dans le back-office : *Exporter en un fichier…* → `business-COM-0042.json` (images incluses).
2. Envoi du fichier sur Discord.
3. Chez le destinataire : *Ouvrir un business…*, ou `./run.sh chemin/business-COM-0042.json`.

Le chargement accepte aussi bien les chemins relatifs (dossier `data/` + `assets/`) que les data URI base64.

## MQTT

Le back-office publie le business sérialisé (JSON compact) sur un topic, en MQTT 3.1.1 / QoS 0. Aucun module externe n'est requis : le client est implémenté dans `dotnet/src/Mqtt/`.

| Variable | Exemple | Rôle |
| ------------------------ | ------------------------------- | -------------------------- |
| `BACKOFFICE_MQTT_URL` | `mqtt://192.168.1.10:1883` | broker |
| `BACKOFFICE_MQTT_HOST` / `BACKOFFICE_MQTT_PORT` | `localhost` / `1883` | alternative à l'URL |
| `BACKOFFICE_MQTT_TOPIC` | `umddcmid3b/business` | topic de publication (**requis** pour le bouton) |
| `BACKOFFICE_MQTT_USERNAME` / `BACKOFFICE_MQTT_PASSWORD` | `ict` / `…` | identifiants du broker |
| `BACKOFFICE_MQTT_TIME_TOPIC` | `umddcmid3b/dg/time` | topic d'heure, abonnement automatique |
| `BACKOFFICE_MQTT_LOG_TOPIC` | `umddcmid3b/log` | topic des logs ouvert/fermé (défaut : `umddcmid3b/log`) |
| `BACKOFFICE_MQTT_COOP_TOPIC` | `umddcmid3b/coop` | topic SERV-Coop (commande `register` au démarrage) |
| `BACKOFFICE_MQTT_CLIENT_ID` | `backoffice-dj-dams` | optionnel |

### Fichier `.env`

Au démarrage, l'application charge le premier `.env` trouvé (`BACKOFFICE_ENV_FILE`, sinon en remontant depuis le binaire ou le dossier courant). Les variables déjà présentes dans l'environnement gardent la priorité. `.env` est ignoré par Git (mot de passe) ; `.env.example` sert de modèle.

```ini
BACKOFFICE_MQTT_HOST=mqqt.blue.section-inf.ch
BACKOFFICE_MQTT_PORT=1883
BACKOFFICE_MQTT_USERNAME=ict
BACKOFFICE_MQTT_PASSWORD=…
BACKOFFICE_MQTT_TIME_TOPIC=umddcmid3b/dg/time
BACKOFFICE_MQTT_TOPIC=umddcmid3b/business
BACKOFFICE_MQTT_LOG_TOPIC=umddcmid3b/log
```

Abonnement à l'heure, sans interface :

```bash
mosquitto_sub -h mqqt.blue.section-inf.ch -u ict -P … -t umddcmid3b/dg/time -v
```

Test en ligne de commande :

```bash
BACKOFFICE_MQTT_URL=mqtt://localhost:1883 BACKOFFICE_MQTT_TOPIC=321/business \
  ./run.sh --publish data/business.json
```

Le bouton *Publier (MQTT)* est désactivé tant que `BACKOFFICE_MQTT_TOPIC` n'est pas défini.

### Logs ouvert / fermé

À chaque **transition** du badge (fermée → ouverte ou l'inverse), l'application publie
une enveloppe UMDD v2 signée de type `log` sur `BACKOFFICE_MQTT_LOG_TOPIC` (défaut `umddcmid3b/log`),
archivée par SERV-Log :

```json
{
    "v": 2,
    "id": "3f6c2a9e-8b41-4d7a-9c5e-1a2b3c4d5e6f",
    "from": "COM-0112",
    "to": "*",
    "ts": "2026-11-23T09:14:02Z",
    "type": "log",
    "payload": { "level": "info", "text": "ma boutique est ouverte" },
    "sig": "base64…"
}
```

Sans clé privée, le log n'est pas publié : un log non signé serait de toute façon marqué
`uncertified origin` par SERV-Log.

- Le texte est `ma boutique est ouverte` ou `ma boutique est fermée` ; `from` reprend
  l'ID du commerce (`COM-XXXX`).
- Le premier état affiché au chargement du business sert de référence : il n'est pas
  publié, seules les transitions le sont (pas de doublon à chaque démarrage).
- La publication se fait en arrière-plan pour ne pas bloquer l'interface ; une erreur
  est signalée dans la barre d'état.

### Enregistrement SERV-Coop

Au démarrage, une fois le business chargé, l'application envoie la commande `register`
à **SERV-Coop** sur `BACKOFFICE_MQTT_COOP_TOPIC` (défaut `umddcmid3b/coop`) : une
enveloppe UMDD de `type: "command"` dont le payload contient la BP et sa spécialité.
Elle la renvoie **après chaque enregistrement** (`Ctrl+S` ou export) : `register` étant
idempotent, la coopérative reçoit ainsi la version à jour du nom, du logo et de la spécialité.

```json
{
    "v": 2,
    "id": "3f6c2a9e-8b41-4d7a-9c5e-1a2b3c4d5e6f",
    "from": "COM-0042",
    "to": "SERV-coop",
    "ts": "2026-12-02T10:00:00Z",
    "type": "command",
    "payload": {
        "command": "register",
        "status": "pending",
        "args": {
            "bp": {
                "Id": "COM-0042",
                "Name": "Le Mille-Miettes",
                "Logo": "data:image/png;base64,iVBORw0KGgo…",
                "PublicKey": "-----BEGIN PUBLIC KEY-----\nMIIB…\n-----END PUBLIC KEY-----",
                "Special": {
                    "Id": "PROD-0104",
                    "Name": "Tarte aux myrtilles",
                    "Picture": "data:image/png;base64,iVBORw0KGgo…",
                    "Price": 650
                }
            }
        }
    },
    "sig": "base64…"
}
```

- L'enveloppe est **signée** par la clé privée de la BP. Le `register` est l'unique
  exception tolérée : la coopérative ne connaît pas encore la clé, elle enregistre
  l'acteur en **TBC** et attend une confirmation humaine.
- Les images `Logo` et `Picture` sont **toujours embarquées** en data URI base64, le prix
  `Price` est en **centimes** : SERV-Coop reçoit une BP autonome, conforme au schéma `bp`.
- Une image introuvable est remplacée par un PNG neutre (`data:image/png;base64,…`, fond
  `#1B212B`) et signalée dans la barre d'état : l'envoi n'est pas bloqué, la BP reste
  conforme au contrat `image`.
- Une image trop volumineuse (> 300 000 caractères base64) est réduite en PNG avant
  l'envoi : un message trop long est refusé par le broker et la BP n'arriverait jamais.
- L'application attend `registerReply` / `setStatusReply` et affiche dans la barre d'état
  le motif d'un refus, au lieu de supposer que l'envoi a réussi.
- Après `register`, `setStatus` annonce `open` ou `closed` : au démarrage, à chaque
  transition du badge, et réémis environ toutes les 55 s pour corriger une bascule
  manquée pendant une mise en veille.
- Si SERV-Coop répond « BP inconnue » (service redémarré), la BP est **réenregistrée**
  automatiquement puis son état réannoncé : l'affichage revient sans redémarrer l'app.
- La clé publique vient de `BACKOFFICE_BP_PUBLIC_KEY` (PEM, les `\n` littéraux sont
  acceptés) ou de `BACKOFFICE_BP_PUBLIC_KEY_FILE` (défaut `data/bp-public-key.pem`).
- Si aucune clé n'existe, une paire **RSA 2048** est créée une seule fois :
  `data/bp-public-key.pem` et `data/bp-private-key.pem` (ignorés par Git).
- Comme `register` est idempotent, le renvoyer à chaque démarrage met à jour la BP sans
  changer son état : elle reste **fermée** jusqu'au premier `setStatus`.
- L'envoi est silencieux (barre d'état) et n'a lieu que si le broker est configuré ; une
  BP invalide (ID, nom, spécialité, image ou clé) est refusée avant l'envoi, avec le motif.

### Signature des enveloppes (v2) et annuaire

Toutes les enveloppes émises par la BP (`log`, `register`, `setStatus`) sont en **v2** et
signées RSA 2048 / SHA-256 (PKCS#1 v1.5) avec la clé privée de la BP ; la signature voyage
dans `sig` (base64). Le contenu signé est un texte canonique, sinon deux sérialisations
différentes du même JSON produiraient deux signatures incompatibles :

```
UMDD-ENVELOPE
2
<id>
<from>
<to>
<ts>
<type>
<payload JSON canonique>
```

Le payload canonique est un JSON compact à **clés triées** (ordre ordinal) et nombres
normalisés (`24.50` → `24.5`) : la vérification ne dépend donc pas de l'ordre des champs
reçus. Les champs d'enveloppe ne peuvent pas contenir de saut de ligne (ambiguïté de
signature).

En réception, `MqttTimeSubscriber` ne transmet une enveloppe à l'horloge que si
`Envelope.TryVerify` a validé la signature avec la clé publique de l'émetteur, trouvée dans
l'annuaire. **Une enveloppe v1 (non signée) est ignorée**, de même qu'un émetteur inconnu ou
une signature invalide ; le motif s'affiche dans la barre d'état (une fois par 30 s).

#### Clés

| Variable | Défaut | Rôle |
| -------------------------------------------- | ---------------------------- | -------------------------------------- |
| `BACKOFFICE_BP_PRIVATE_KEY` / `…_PRIVATE_KEY_FILE` | `data/bp-private-key.pem` | clé privée qui signe (jamais publiée) |
| `BACKOFFICE_BP_PUBLIC_KEY` / `…_PUBLIC_KEY_FILE` | `data/bp-public-key.pem` | clé publique envoyée dans le `register` |

Au premier démarrage sans clé, une paire RSA 2048 est créée et écrite. Une clé publique
seule est refusée : sans clé privée, la BP ne pourrait plus signer. Les deux fichiers sont
ignorés par Git (`data/bp-*.pem`).

#### Annuaire (`directory` / `directoryReply`)

Au démarrage (et après chaque enregistrement), la BP demande l'annuaire complet :

```json
{
    "v": 2, "id": "…", "from": "COM-0042", "to": "SERV-coop",
    "ts": "2026-12-07T10:00:00Z", "type": "command",
    "payload": { "command": "directory", "status": "pending", "args": {} },
    "sig": "…"
}
```

SERV-Coop répond sur le même topic :

```json
{
    "v": 2, "id": "…", "from": "SERV-coop", "to": "COM-0042",
    "ts": "2026-12-07T10:00:01Z", "type": "command",
    "payload": {
        "command": "directoryReply", "ref": "<id de la requête>", "status": "ok",
        "args": { "actors": [
            { "id": "SERV-time", "publicKey": "-----BEGIN PUBLIC KEY-----…", "status": "confirmed" }
        ] }
    },
    "sig": "…"
}
```

- Seuls les acteurs **confirmés** sont retenus : `tbc`, `pending`, `unconfirmed`, `rejected`
  et `refused` sont ignorés ; une clé non PEM est écartée.
- L'annuaire est mémorisé dans `coop-directory.json` (surcharge
  `BACKOFFICE_COOP_DIRECTORY_FILE`, défaut à côté du business) : il reste utilisable quand
  la coopérative est injoignable.
- La première réponse n'est pas vérifiable (la clé de `SERV-coop` vient de l'annuaire
  lui-même) : confiance au premier usage. Les réponses suivantes sont vérifiées dès que la
  clé de `SERV-coop` est connue.
- Sans annuaire, les messages d'heure sont refusés : l'horloge retombe sur `time.json`.

La publication brute du business (`--publish`, bouton *Publier (MQTT)*) n'est pas une
enveloppe : elle reste un JSON de BP non signé, hors de ce contrat.

## Référence commune des modèles (TODO d'équipe)

Le modèle de référence vit dans `dotnet/src/Model/`. Reste à décider **où** cette référence commune doit être publiée : dépôt Git partagé, fichier `schema/business.schema.json`, ou package NuGet. En attendant, les échanges utilisent le JSON `ID` / `Name` / `Logo` / `Special` décrit plus haut.
