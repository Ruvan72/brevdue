# Brevdue

*Brevdue is Danish for carrier pigeon: your messages fly straight from your phone to your PC, never through the cloud.*

Read and send your phone's messages from a Windows PC over Bluetooth. Works with iPhone and Android, also several phones at the same time. No Mac, no cloud service and no app on the phone.

> **Your messages stay on your own PC.** Messages, SMS, contacts and drafts are stored only on your own PC, encrypted, and only your Windows user can open them. There is no account, no cloud, no analytics and no tracking. The app only goes on the internet to ask GitHub whether there is a new version of the app, and to download it. [More about privacy](#privacy).

![The Brevdue window: switching between two phones, writing to a group chat and searching for a message](docs/images/demo.gif)

*Demo mode with invented data. The app is in English and Danish, and [more languages are easy to add](src/Brevdue.App/Languages/README.md).*

> **Status:** early versions. Messages can be sent and received with a real iPhone and a real Android phone, but some features still need testing. See [PLAN.md](PLAN.md) (in Danish) for the current state.

## Features

- **Conversations in one place.** Messages are grouped by person, with names and pictures from the phone's contacts.
- **Several phones at the same time.** Each conversation shows which phone it belongs to, and you can show one phone at a time. A number on each phone's name shows its unread messages. Replies always go out from the phone the conversation belongs to, and one phone can be out of range without affecting the others.
- **Battery level.** An iPhone's battery level is shown beside the phone at the top, and for each phone in the setup guide. Android phones do not tell it over Bluetooth.
- **Group messages.** A group is a conversation of its own, with the sender's name above each message, and you can write to the whole group. To start a new group, add several people under **To** in a new message. If an iPhone does not tell exactly who is in a group, you choose the members once before the app sends anything.
- **Pinned people.** Keep the people you write with most at the top, sorted by name. Point at a person in the list and click the pin.
- **Delete a message or a conversation.** Right-click a message and choose **Delete message**, or right-click a person in the list and choose **Delete conversation** to remove everything from that sender, such as spam. It is deleted from the PC only, not on the phone or for the person you write with, and it is not fetched again.
- **Drafts are never lost.** Every keystroke is saved, so your text survives a lost connection or a restart.
- **Reconnects by itself** when the phone is back in range.
- **No accidental duplicates.** If the connection drops while a message is being sent, the app shows that the outcome is uncertain and lets you decide whether to try again.
- **Read status both ways.** Reading a message on one device marks it as read on the other.
- **Windows notifications** with a reply field, and a tray icon that keeps the app running when the window is closed. The tray icon and the taskbar button show the number of unread messages. If Windows does not accept the notifications, for example because the app runs as administrator, simple ones without a reply field are used. Try them under **About Brevdue**.
- **Updates itself.** New versions are fetched in the background and installed when you close the app, or at once with **Restart now**. You can also look for one under **About Brevdue**.
- **In English and Danish**, following Windows' language. Choose another one under **About Brevdue**. [Adding a language](src/Brevdue.App/Languages/README.md) only takes one file.
- **Search** in conversations and messages. Hits are highlighted, and you can jump to the previous or next one (Shift+F3 and F3).

## Limitations

These come from what the phones offer over Bluetooth:

| | iPhone | Android |
|---|---|---|
| History | Only the 10 most recent incoming messages. The app keeps its own history from the first time it connects. | Up to 1000 received and 1000 sent messages the first time |
| Messages written on the phone | Only in groups that another phone in the app is also in | Shown in the conversation |
| Messages sent from the PC | The phone chooses the type | Sent as SMS, also in RCS chats |
| Messages sent from the PC to a group | The phone chooses the type | Sent as MMS, also in RCS groups, where receivers see it outside the group. The app says so above the text field |
| Recognising group messages | Only from the notification for the message. Without one, for example if the conversation is muted or open on the phone, the message is shown as a private one | Always |

Pictures and files cannot be received. The app shows that one arrived, and you open it on the phone. The app does not show whether a message is iMessage, RCS or SMS.

On an iPhone, two groups with the same number of people can look alike when the notification only says "and 3 others". Check the names at the top of the conversation before you write.

Pictures from Android have not been tested yet. Android has only been tested with one Xiaomi phone, and other models may behave differently.

## Getting started

You need:

- A PC with Bluetooth. The app is tested on Windows 11.
- An iPhone or an Android phone
- To build the app: the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), version 10.0.400 or a later 10.0 release

### 1. Install or run the app

Download `Brevdue-<version>-setup.exe` from the [latest release](https://github.com/Ruvan72/brevdue/releases/latest) and run it. It installs for the current user, does not need administrator rights and updates itself. The program is not signed yet, so Windows may warn about an unknown publisher: choose **More info** and **Run anyway**.

To make a setup program yourself, build it with:

```powershell
dotnet publish src/Brevdue.App -c Release -p:Installer=true
```

It is saved as `artifacts/Brevdue-<version>-setup.exe`. It contains everything the app needs, so it also works on a PC without .NET. A version you build yourself does not update itself.

The app can start in the tray when you sign in to Windows. Choose this during setup, in the setup guide or in the tray icon's menu.

To run the app without installing it:

```powershell
dotnet run --project src/Brevdue.App
```

To look around without a phone, start it in demo mode:

```powershell
dotnet run --project src/Brevdue.App -- --demo
```

### 2. Connect your phones

A setup guide opens the first time. It checks each step and shows when the phone is connected. To open it again, for example to add, rename or stop using a phone, click the phone button at the bottom left.

1. On the phone, open the Bluetooth settings and keep that page open.
2. Select the phone in the guide, and confirm the code on both devices.
3. Give the PC access to messages and contacts:
   - **iPhone:** tap **(i)** next to the PC, and turn on **Show Notifications** and **Sync Contacts**.
   - **Android:** allow messages and contacts when the phone asks, or in the settings for the PC on the phone's Bluetooth page.

To stop using a phone, open its menu (**...**) in the guide. You can keep its messages on the PC, or remove the phone completely with its messages, drafts and contacts. Nothing is deleted on the phone itself.

If the phone does not appear in the guide, pair it in Windows under **Settings > Bluetooth & devices > Add device**. The guide notices and continues.

### If Microsoft Phone Link is in the way

Phone Link uses the same Bluetooth connection and blocks Brevdue while it runs. If that happens, the app offers a button that closes it.

Phone Link can also break the pairing, so the phone looks paired but cannot be reached. The app then shows **Pair again**. It closes Phone Link, removes the broken pairing from Windows and pairs the phone again. You only make the phone forget the PC and confirm the code. Your conversations are kept. You can also choose **Pair again** in the phone's menu in the guide.

## Keyboard shortcuts

| Shortcut | Action |
|---|---|
| `Ctrl` + `N` | New message |
| `Enter` | Send |
| `Shift` + `Enter` | New line |
| `Ctrl` + `+` / `Ctrl` + `-` | Larger or smaller text |
| `Ctrl` + `0` | Reset text size |

## Privacy

All your data is private and stays on your own PC:

- **Stored only on your PC.** Messages, SMS, contacts and drafts are kept in an encrypted database in `%LOCALAPPDATA%\Brevdue`. The key is protected by Windows and can only be unlocked by your Windows user.
- **Straight from the phone.** The app talks to the phone directly over Bluetooth. Nothing passes through a server, and there is no account, cloud service, analytics or tracking.
- **The only request to the internet is about updates.** Once a day, the installed app asks GitHub whether there is a new version, and downloads it if there is. The request says nothing about you or your messages. It only contains what any web request does, such as your IP address. The app skips it on a metered connection, and a version you build yourself never asks.

The first time a version with support for several phones starts, it saves a copy of the old database in the same folder as `messages-backup.db`. The copy is encrypted with the same key.

Windows notifications show the sender and the text of a new message. Windows keeps them in its own notification history, outside the encrypted database, and may show them on the lock screen. You can change this under **Settings > System > Notifications > Brevdue**.

`errors.log` in the same folder only holds the type and place of an error, never names, numbers or message text.

## Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org).

- Committers and reviewers: [Ruvan Fernando](https://github.com/Ruvan72)
- Approvers: [Ruvan Fernando](https://github.com/Ruvan72)

The setup program is built from this repository by [GitHub Actions](.github/workflows/build.yml), and each signing is approved by hand.

Privacy policy: Brevdue does not transfer any information to other networked systems, apart from the update check described under [Privacy](#privacy), which sends nothing about you or your messages.

## Authors

Ruvan Fernando and Claude (Anthropic).

## License

[MIT](LICENSE). iPhone is a trademark of Apple Inc. This project is not affiliated with Apple, Google or Microsoft.

## Development

```powershell
dotnet build
```

The version number is set in `Directory.Build.props`. The app shows it, with the commit it was built from, under **About Brevdue**: the info button at the bottom left, or the tray icon's menu.

### Publish a new version

1. Raise `<Version>` in `Directory.Build.props`, and commit.
2. Run `.\installer\release.ps1 -Notes "What is new"`.

The script builds the setup program, signs it and publishes it as a release in this repository. Installed copies fetch it within a day.

With code signing from SignPath, the setup program is built on GitHub instead:

1. Raise `<Version>` in `Directory.Build.props`, commit and push.
2. Run **Actions > Build > Run workflow**, and approve the two signing requests in SignPath.
3. Run `.\installer\release.ps1 -FromBuild <run id> -Notes "What is new"`, from the same commit.

The workflow needs the repository variable `SIGNPATH_ORGANIZATION_ID` and the secret `SIGNPATH_API_TOKEN`. The artifact configurations to set up in SignPath are in [.signpath](.signpath/artifact-configurations).

The app only installs versions signed with the private key in `%USERPROFILE%\.brevdue\update-key.txt` (or `.iphonelink`, where it was kept under the old name of the app). Keep a copy of that file in a safe place, and never share it. Without it, installed copies can never be updated again.

The script builds the repository and the public key into the app with `-p:UpdateRepository` and `-p:UpdateKey`. A build without them never updates itself. To publish versions of your own copy, make a key with `.\installer\release.ps1 -CreateKey`, and pass your releases repository with `-Repository owner/name`.

Close Brevdue before building, because a running app locks its own files.

| Folder | Contents |
|---|---|
| `src/Brevdue.App` | The WinUI 3 app |
| `src/Brevdue.Core` | The protocols, independent of Windows |
| `src/Brevdue.Data` | Encrypted storage, synchronisation and the outgoing queue |
| `src/Brevdue.Bluetooth` | Bluetooth connections through the Windows APIs |
| `installer` | The setup program, made with [Inno Setup](https://jrsoftware.org/isinfo.php) |
| `spikes/BluetoothProbe` | Command-line tool for testing against a real phone |

The app uses these Bluetooth protocols:

- **MAP** to read and send messages, and to be told about new ones
- **PBAP** to fetch contacts
- **ANCS** to see which group a message from an iPhone belongs to. It sends the notifications from all apps, but the app only keeps those from Messages, and only in memory while it runs

MAP and PBAP run on top of **OBEX**.

To see what BluetoothProbe can do:

```powershell
dotnet run --project spikes/BluetoothProbe -- help
```

Names, numbers and message text are hidden in its output unless you add `--show-content`. Results from testing with a real iPhone are in [docs/fase0-resultater.md](docs/fase0-resultater.md) (in Danish).
