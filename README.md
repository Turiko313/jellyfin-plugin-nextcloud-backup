# Sauvegarde Nextcloud pour Jellyfin

Extension pour Jellyfin 12.4 sous Linux ou Docker, avec Nextcloud installé à la racine d’un domaine HTTPS. Elle utilise le moteur natif de sauvegarde et les tâches planifiées de Jellyfin. Le serveur Jellyfin communique directement avec Nextcloud.

## Installation

Dans **Tableau de bord → Extensions → Gérer les dépôts → Nouveau dépôt**, ajouter **Sauvegarde Nextcloud** avec l’adresse suivante.

~~~text
https://raw.githubusercontent.com/Turiko313/jellyfin-plugin-nextcloud-backup/main/manifest.json
~~~

Afficher toutes les extensions, ouvrir **Sauvegarde Nextcloud**, installer puis redémarrer Jellyfin. Utiliser une session administrateur sur un réseau de confiance, de préférence en HTTPS.

## Connexion

1. Créer un dossier privé dans Nextcloud, idéalement avec un compte dédié. Relever son chemin depuis la racine des fichiers et le numéro de son lien interne /f/…
2. Dans **Tableau de bord → Sauvegarde Nextcloud**, indiquer le serveur HTTPS seul, le nom du compte, le chemin du dossier et son numéro. Cliquer sur **Préparer la connexion** puis **Autoriser dans Nextcloud**. Garder la page Jellyfin ouverte.
3. Vérifier la mention **Dossier vérifié**. Le bouton **Vérifier ou envoyer le dernier ZIP** utilise la dernière sauvegarde locale, y compris si elle a été créée manuellement avec des options différentes.
4. Dans **Tâches planifiées**, ajuster le déclencheur du dimanche à 4 h, heure du serveur. L’exécution manuelle de la tâche crée une nouvelle archive. En cas d’analyse de bibliothèque, la tâche peut patienter trois heures.

## Fonctionnement et limites

Chaque tâche crée un ZIP local avec base de données et configuration, sans les options métadonnées, sous-titres ou Trickplay. Les médias ne sont pas inclus. Toutes les sauvegardes locales sont conservées.

## Historique sur Nextcloud

Dans la page de l’extension, activer **Conserver les 3 derniers ZIP sur Nextcloud**. Par défaut et après une nouvelle connexion, la conservation est illimitée. L’activation seule ne supprime rien. La tâche et la vérification manuelle appliquent la limite après comparaison SHA-256 réussie.

La limite inclut les ZIP manuels et automatiques du dossier sélectionné portant le nom natif jellyfin-backup-AAAAMMJJhhmmss.zip. La date du nom de fichier détermine leur ordre. Les archives renommées ou placées dans un sous-dossier sont ignorées. Réserver ce dossier à un seul serveur Jellyfin.

Avant suppression, les ZIP candidats sont relus un par un dans un fichier temporaire privé afin de vérifier leur manifeste. Prévoir le trafic de ces lectures et assez d’espace temporaire pour le plus gros ZIP. L’extension vérifie le dossier, les trois archives à conserver et la version du fichier à supprimer. Une erreur de lecture ou un changement détecté interrompt le nettoyage. Nextcloud peut conserver les fichiers supprimés dans sa corbeille.

L’extension contrôle le numéro du dossier avec PROPFIND, envoie des blocs de 10 Mio puis demande un déplacement sans écrasement. Elle relit le fichier distant pour comparer les empreintes SHA-256. Un fichier déjà présent est comparé sans remplacement. Un échec laisse la copie locale disponible. Prévoir le trafic de la relecture. Le dossier doit autoriser la lecture et l’écriture. Les redirections HTTP ne sont pas suivies.

Les ZIP restaurables contiennent des données privées en clair. Limiter les droits du dossier Nextcloud. Pour restaurer, télécharger le ZIP, le replacer dans le dossier des sauvegardes Jellyfin et utiliser la page **Sauvegardes** après avoir sécurisé l’installation existante.

Le mot de passe d’application peut donner accès à d’autres fichiers du compte. Il est stocké en clair dans .nextcloud-backup/access.json sous le dossier de données principal du serveur, hors de la configuration archivée. Permissions Unix 0700 sur le dossier et 0600 sur le fichier. Protéger les partages et les sauvegardes du système hôte. Après déconnexion, remplacement ou tentative de liaison inachevée, révoquer les autorisations inutilisées dans **Nextcloud → Paramètres personnels → Sécurité**. Pour désinstaller, déconnecter, supprimer la tâche ou son déclencheur si nécessaire, puis retirer l’extension.

## Développement

Le SDK .NET 10 et PowerShell 7 permettent de lancer package.ps1. Publier l’archive exacte correspondant au manifeste. Le workflow teste le paquet compilé dans un réseau Docker isolé avec un serveur HTTPS fictif et un Jellyfin vierge. Les identifiants de test sont synthétiques.
