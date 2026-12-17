# Translating iPhoneLink

Each file in this folder is one language of the app, named by its language code: `en.json` is English, `da.json` is Danish. The files are built into the app, and every language here appears by itself in the app's list of languages. No code needs to change.

## Add a language

1. Copy `en.json` and name the copy after the language code Windows uses, such as `de.json`, `sv.json`, `nb.json` or `pt-BR.json`.
2. Set `"Language.Name"` to the name of the language in the language itself, such as `"Deutsch"`.
3. Translate the text to the right of each colon. Leave the names to the left as they are.
4. Try it in demo mode, with invented messages: `dotnet run --project src/iPhoneLink.App -- --demo --language de`, with your own code instead of `de`. You can also choose the language under **(i)** at the bottom left of the app.
5. Open a pull request.

A text that is missing from a file is shown in English, so a translation can be done a little at a time.

## Good to know

- `{0}`, `{1}` and so on are replaced with a name, a number or a version. Keep them, but move them to wherever they belong in the sentence.
- `\n` is a line break.
- Keys that start with `Display.` and end with a format are date and time patterns, such as `"dddd d MMMM"`. They follow [.NET's date format](https://learn.microsoft.com/dotnet/standard/base-types/custom-date-and-time-format-strings), and the day and month names come out in your language by themselves.
- When a text names a button, use the same words as that button's own text, so people can find it.
- Lines that start with `//` are comments, and a comma after the last text is allowed.
- Windows starts the app in its own display language when there is a file for it, and in English when there is not. The user can choose another language under **(i)**.

The setup program has a few texts of its own, in `installer/iPhoneLink.iss` under `[CustomMessages]`. Adding your language there is welcome, but not needed: it is shown in English otherwise.
