<sup>***Looking for [Google Play Store](https://github.com/ANU-CHEEKI-BREEKI/google-play-console-prices-localizer) analog?***</sup>

---

Have you ever created ***IAPs*** (In-App Purchases) for your app on Apple App Store?

Have you thought about ***setting regional prices*** to make purchases more accessible in countries with lower purchasing power?

Doing this ***manually***, even for a single IAP, ***is a nightmare...***

In this repository, there is a program that will help you ***automatically*** update all prices according to your *regional pricing template*.

---

### How to use

One command:

    dotnet run -- localize

And all prices will be localized!

**Or you can run the program without parameters. It will display a more detailed help in the console.**


**You also need to set up `../config.json` file** [Instructions from Apple](https://developer.apple.com/documentation/appstoreserverapi/creating-api-keys-to-authorize-api-requests)

Also you can provide some comand parameters each time calling `localize`, or setup this config to use 'default' parameters

    {
        "KeyId": "XYZ123ABC",
        "IssuerId": "11111111-AABB-CCDD-EEFF-123456ABCDEF",
        "PrivateKeyFilePath": "../../AuthKey_XYZ123ABC.p8",

        "AppId": "1234567890", // your app AppleId from App Store Connect App info page
        "LocalizedPricesTemplateFilePath": "",
        "ProductDefinitionsFilePath": "./product-definitions.csv",
        "AppMetadataFilePath": "",
        "AchievementTranslationsFilePath": "./achievement-translations.csv",
        "IapTranslationsFilePath": "./iap-translations.csv",
        "SourceLocales": ["en-US", "uk"],

        "DefaultRegion": "USA",
        "DefaultLocale": "en-US",
        "Iap": ""
    }

all paths in config are relative to config.json location

base prices come from the `default_price` column of `product-definitions.csv` - the same file
`export-iaps` writes and `create-iaps` reads, so every command shares one source of prices.
No csv yet? Run `export-iaps` once and it is created from what the store has now.

you can define rounded prices, the program will subtract 0.01 from them automatically

There are your default setup if you run program as `dotnet run -- localize` instead of running executable

<img width="312" alt="image" src="image.png" />


---

### How it works

In the file `./configs/localized-prices-template.json`, there are multipliers for each country's prices.

    {
        "USA": 1.0,
        "AFG": 0.25,
        "AGO": 0.4,
        "AIA": 1.0,
        "ALB": 0.5,
        "ARE": 1.0,
        "ARG": 0.4,
        "ARM": 0.45,
        //...
    }

- The program retrieves a list of all IAPs using the [App Store Connect API](https://developer.apple.com/documentation/appstoreconnectapi), and takes each product's base price from the `default_price` column of `product-definitions.csv` (run `export-iaps` once to create it).
This is the price you can also set manually in the App Store Connect by clicking on "Edit".
- Then, the program multiplies the local prices by the corresponding multipliers from the `localized-prices-template.json` file.
- Then, 0.01 is subtracted from the price to make round prices like `10$` become `9.99$`.
- Since Apple des not allow to set any price you want, program vill search closest available price point in the list provided by [App Store Connect API](https://developer.apple.com/documentation/appstoreconnectapi)
- Territories whose multiplier is `1.0` are not written as manual prices: Apple equalizes them from the base price
  and keeps re-equalizing them after every currency or tax change (Apple's own price updates skip manual prices).
  Only territories with their own multiplier, or whose round price was moved to a `.99` one, get a manual price.
- Every run writes the plan (product, territory, current, new, `manual` / `auto`) to `localize-plan.csv` next to the
  product definitions csv; `-n` / `--dry-run` stops there and sends nothing.
- Finally, the program uses the [App Store Connect API](https://developer.apple.com/documentation/appstoreconnectapi) to update the local prices for IAPs in your project on the App Store Connect.

#### What changed in December 2026

- **Multiplier `1.0` territories are left to Apple.** Before, `localize` wrote every territory as a manual price.
  Apple never touches a manual price, so after Apple's own currency and tax updates (it re-priced Turkey, Egypt,
  Colombia, Botswana and Rwanda on 2026-12-03) those territories kept the old local price. Now a territory with
  multiplier `1.0` whose chosen price point is the same as Apple's equalized one is left out of the manual list,
  and Apple keeps it up to date. Nothing changes in the prices themselves on the day of the switch.
- **A plan before every write.** `localize` reads the current price of every product in every territory and
  writes `localize-plan.csv`: `product_id, base_price, territory, currency, current, new, change_percent,
  multiplier, mode` (`base`, `auto` = left to Apple, `manual`). With `-n` it stops there, so a price run can be
  checked before anything reaches the store:

        dotnet run -- localize -n
        dotnet run -- localize -n --iap com.YourCompany.YourGame.pack_a
        dotnet run -- localize

- **The template.** 28 territories had a lower multiplier than the same country in the Google Play tool's
  template, which made the App Store the cheaper store there. They were raised to the Google value (for example
  `ARM` 0.45 -> 0.5, `MUS` 0.5 -> 0.65, `VEN` 0.3 -> 0.4). The App Store multiplier may be higher than Google's on
  purpose (an iPhone owner can pay a bit more), never lower.

---

### The API is slow, the tool works around it

The [App Store Connect API](https://developer.apple.com/documentation/appstoreconnectapi) is REST
only, and what actually limits a price run is the
[hourly request quota](https://developer.apple.com/documentation/appstoreconnectapi/identifying-rate-limits),
not the latency. `localize` deals with both ends of that:

- **one request per multiplier instead of one per territory**: the pricing template only has a
  handful of distinct percentages, so an anchor price point per percentage plus one
  `equalizations` call hands back the matching point of every territory at once
- **a few products at a time**: 4 by default, `--parallel 1..8` by hand. The auto choice reads the
  `X-Rate-Limit` header the api sends back and drops to one-by-one when the remaining quota would
  not cover the run
- **retries**: a 429 waits out the `Retry-After`, a 5xx gets a growing pause, and a failed product
  is named at the end in a ready-to-run `localize --iap` line - a product either gets its whole new
  schedule or keeps the old one, so the rerun is safe

Localizing 27 products used to take ~2 hours; now a run like that fits in a few minutes.

---

### Profiles: never type `--config` again

The app configs live outside of this (public) repo, so every command used to need
`--config <path>`. Register the path once under a name instead:

    dotnet run -- config add titan-souls ../apps-configs/titan-souls
    dotnet run -- config add island-raid ../apps-configs/island-raid

The first profile you add becomes the current one, so from now on plain `dotnet run -- list`
just works. To switch:

    dotnet run -- config use island-raid
    dotnet run -- config list

    dotnet run -- list --profile titan-souls     # one-off, current profile stays

Profiles are stored in `~/.config/ios-iap/profiles.json`, the same way `gcloud` or `gh` keep
theirs. The config is picked in this order: `--config <path>`, `--profile <name>`, the current
profile, and finally `../config.json`.

---

### A couple more commands

- 

    list [-l] [-v]


    description:
            Lists all One-time products in the project, and their prices for
            specified region.

    options:
    -p                           Include pricing
    -l                           Include local pricing for all regions. Only if -p is specified
    -v                           Include detailed verbose output
  
- 


    localize [--products <path-to-product-definitions.csv>] [--localized-template <path-to-localized-template.json>] [--iap <id[,id...]>] [--parallel <n>] [--plan <path>] [-n|--dry-run] [-v] [-l]


    description:
            Recalculates prices for all regions based on the default currency price
            provided in your JSON config and localized prices template.

    options:
    --products <path>            Specifies path to the product definitions csv the base prices are read
                                from. If not specified, used path from global config json
                                ('ProductDefinitionsFilePath').
    --localized-template <path>  Specifies path to json with percentages for each region that needs to
                                be localized. Default path is:
                                ./configs/localized-prices-template.json
    --iap <id[,id...]>           Run only for these In-App Purchases, a comma separated list of product
                                ids. Default is every product.
    --parallel <n>               How many products to localize at once, 1 to 8. Without it the tool
                                decides from the quota the api reports, normally 4.
    -v                           Include additional verbose output
    -l                           Include local pricing for all regions

  
- 

    restore [--products <path-to-product-definitions.csv>] [-v] [-l]


    description:
            Recalculates prices for all regions based on the default currency price
            provided in your JSON config.

    options:
    -v                           Include additional verbose output
    -l                           Include local pricing for all regions

- 

    export-iaps [--products <path-to-product-definitions.csv>] [--locale <locale>] [--region <region>] [--iap <id[,id...]>] [-v]


    description:
            Exports all In-App Purchases into a product definitions csv, ready to
            be edited in a spreadsheet and fed back to 'create-iaps'.
            The price column is the base price in the default region. Prices for
            all the other territories are not exported, 'localize' recalculates
            them from the percentage template.
            The title and the description are the In-App Purchase localization in
            the configured locale, the rest of the locales are not exported.
            An existing csv at the target path is overwritten.

    options:
    --products <path>            Specifies path to the csv to write. If not specified, used path from
                                global config json ('ProductDefinitionsFilePath').
    --locale <locale>            Locale of the exported localization. Default is en-US, or locale
                                specified in global config.json.
    --region <region>            Territory the exported base price is read from. Default is USA, or
                                region specified in global config.json.
    --iap <id[,id...]>           Run only for these In-App Purchases, a comma separated list of
                                product ids. Default is every product.
    -v                           Include additional verbose output

- 

    create-iaps [--products <path-to-product-definitions.csv>] [--locale <locale>] [-v]


    description:
            Creates In-App Purchases in App Store Connect from the product
            definitions csv. Products that already exist are not re-created.
            Every created product gets a localization (en-US by default), is made
            available in all territories, and receives its base price from the
            'default_price' column.
            If a product with the same product id already exists, it is skipped: it
            is never re-created and its prices are never touched. Only a missing
            localization or a missing availability is added to it.
            The csv separator is detected automatically, both ';' and ',' are
            supported.

    options:
    --products <path>            Specifies path to csv with product definitions. If not specified,
                                used path from global config json.
    --locale <locale>            Locale of the created localization. Default is en-US, or locale
                                specified in global config.json
    -v                           Include additional verbose output

- 

    config [list | add <name> <path> | use <name> | remove <name> | path]


    description:
            Manages named profiles, so a command can run without --config.
            A profile is just a name for a config.json path, kept in your home
            directory (`~/.config/ios-iap/profiles.json`).
            This command does not talk to App Store Connect.

    subcommands:
    list                         Show every profile. The current one is marked with '*'. This is the
                                default when no subcommand is given.
    add <name> <path>            Register a config.json under a name, or point an existing name at a
                                new path. A folder that contains config.json works too. The first
                                profile added becomes current.
    use <name>                   Make a profile the current one.
    remove <name>                Forget a profile. The config file itself is not touched.
    path                         Print where the profiles file lives.

---

### Declaring products to create

`create-iaps` reads products from the csv pointed to by `ProductDefinitionsFilePath` (or `--products`).

The easiest way to get that file is to let `export-iaps` write it for you, then add a line to it:

    dotnet run -- export-iaps       # App Store Connect -> product-definitions.csv
    # ... copy a line, change the product id, the price and the texts ...
    dotnet run -- create-iaps       # product-definitions.csv -> App Store Connect

Existing products are skipped by `create-iaps`, so re-feeding the whole exported file only creates
the lines you added.

`--iap` takes a comma separated list, and every command that touches products accepts it. So the
products you just added can be priced without touching the other ones:

    dotnet run -- localize --iap com.YourCompany.YourGame.pack_a,com.YourCompany.YourGame.pack_b

An id that matches nothing is reported, so a typo does not look like a clean run that did nothing.

    product_id;reference_name;type;default_price;localized_title;localized_description
    com.YourCompany.YourGame.no_ads;no_ads;non-consumable;5;Disable annoying ads;Disable annoying ads
    com.YourCompany.YourGame.crystals_1;crystals_1;consumable;1;Tiny of Gems;Tiny of Gems

- `type` is one of `consumable`, `non-consumable`, `non-renewing-subscription`
- `default_price` is the price in your `DefaultRegion`, and `0.01` is subtracted from round prices automatically, just like in `restore`
- columns are matched by their header name, so their order does not matter
- the separator is detected automatically, so a table exported from macOS Numbers / Excel / Google Sheets works as is, with either `;` or `,`
- a title line above the header (like the sheet name Numbers exports) and quoted cells containing separators are handled

Products are created as **available in all countries and regions**, with `en-US` localization by default.
Rerunning the command is safe: products that already exist are skipped and their prices are left alone.

### Review screenshots of the products

A product without a review screenshot stays at `Missing Metadata` and can not be submitted. Dragging one
picture per product into App Store Connect is the step `import-iap-screenshots` takes over:

    dotnet run -- import-iap-screenshots                  # empty folder: lists the products that have none
    # put one picture per product into ./iap-screenshots, named after the product
    dotnet run -- import-iap-screenshots -n               # check the files, print the plan, sent nowhere
    dotnet run -- import-iap-screenshots                  # upload

- a file is named after its product: the full id (`com.YourCompany.YourGame.crystals_1.png`) or the part
  after the last dot (`crystals_1.png`) when exactly one product ends with it. png or jpeg
- a product that has no screenshot gets one; a product that already has one keeps it unless `--replace`
  is given. A product holds one review screenshot, so `--replace` deletes the old one right before the
  upload. Products waiting for or in review take no changes and are skipped
- the same picture under several names is fine, review screenshots may repeat
- a product whose screenshot has the md5 checksum and size of its file is skipped (App Store Connect keeps
  both, the file name it renames to `SOURCE`), so a run that failed halfway sends only the rest when run again
- Apple checks every image after the upload; the command waits for the verdict and prints the reason of
  every refusal. Apple publishes no size rule for these screenshots, so its verdict is the check. A
  landscape iPhone screenshot (2436x1125) has been accepted
- every run ends with the products that still have no review screenshot

`--dir` (or a positional path) moves the folder, `--iap <id,id>` narrows a run. The screenshot is seen by
App Review only, nothing is submitted.

---

### Localizing the app store page

Translating the product page by hand means clicking through a language dropdown once per language, per field, per version. These three commands turn that into a csv round trip.

    dotnet run -- export-metadata            # App Store Connect -> AppMetadata.csv
    # ... translate the table with whatever tool you like ...
    dotnet run -- import-metadata            # AppMetadata.csv -> App Store Connect

The fields covered are the localizable texts of the product page:

| field | lives on |
|---|---|
| `name` | App Information |
| `subtitle` | App Information |
| `promotional_text` | app store version |
| `description` | app store version |
| `whats_new` | app store version |
| `keywords` | app store version |

The exported table has one row per field and one column per language:

    "Key","Id","Shared Comments","English (United States)(en-US)","Ukrainian(uk)"
    "name","name","App Information > Name. Max 30 characters.","Titan Soul: Action RPG Offline","Titan Soul: Action RPG Offline"
    "subtitle","subtitle","App Information > Subtitle. Max 30 characters.","A challenging souls like aRPG","Хардкорна souls-like aRPG"

- rows are matched by the `Key` column, so the order of rows and columns does not matter
- a language is identified by the **locale code in the trailing parentheses** of its column, `English (United States)(en-US)` and `en-US` mean the same thing. Adding a language is just adding a column
- **empty cells never erase anything**, they mean "not translated"

#### Validation

The whole table is checked against the App Store Connect limits **before the first write goes out**, and a single bad value stops the run with nothing sent:

    [VALIDATION] 13 values would be rejected by App Store Connect:

       keywords           de-DE (column 'de')          103 characters, the limit is 100
       keywords           el                           106 characters, the limit is 100
       subtitle           vi                           33 characters, the limit is 30

    nothing was sent. Fix the table and run again,
    or pass --force to send everything that is valid and skip the values listed above.

This matters because the writes are not transactional: without the check, a table with one long keyword line leaves half the languages updated and half not, and the next attempt has to be reasoned about instead of just re-run.

`--force` runs anyway and skips exactly the values listed in the report. `-n` always continues past validation, since a dry run can not send anything either way.

#### Locale codes

The App Store has its own locale codes, and a translation table usually carries plain language codes instead. `import-metadata` maps them before sending anything:

    'pt' -> 'pt-BR' (already on the app)
    'es' -> 'es-MX' (already on the app)
    'de' -> 'de-DE' (App Store default for this language)
    'zh' -> 'zh-Hans' (App Store default for this language)

When the app already has a localization for that language, **the app wins** — a `pt` column goes into the `pt-BR` page you already maintain instead of creating a second Portuguese. Otherwise the App Store default is used (`es` → `es-ES`, `fr` → `fr-FR`, `ar` → `ar-SA`, ...).

The App Store only shows product pages in 50 languages, so a column for anything else (Bulgarian, Estonian, Albanian, Bosnian, Filipino, Irish, Latvian, Lithuanian, Nepali, Serbian, Persian, ...) is **skipped with a warning and no request at all**. The list lives in `src/AppStoreLocales.cs` if Apple ever adds one.

- values that already match App Store Connect are not re-sent, so re-running after a partial failure is cheap
- a text longer than the field limit is skipped with a warning instead of failing the whole locale
- run `import-metadata` with `-n` first to see exactly what would change

Both commands work on the **editable** version (the one you are preparing for submission) and the **editable** App Information, since a released version does not accept edits. Pass `--version <x.y.z>` to pin a different one.

Without a path argument the table is read from / written next to your `config.json`, or on the Desktop when there is no config directory.

- 

    export-metadata [<path-to-output.csv>] [--version <x.y.z>] [-v]

- 

    import-metadata [<path-to-translations.csv>] [--version <x.y.z>] [--force] [--no-create] [-n] [-v]


    options:
    --version <x.y.z>            Write to this exact app store version instead of the editable one.
    --force                      Run even though validation found problems: every value that would
                                be rejected is skipped, everything else is sent.
    --no-create                  Do not create localizations for locales the app does not have yet.
    -n                           Dry run: print everything that would change, without writing.
    -v                           Include additional verbose output

- 

    create-all-locales [--version <x.y.z>] [-n] [-v]

    Creates all 50 App Store Connect supported localizations on the editable version and app info page.
    Uses existing primary locale texts as initial values so that 'export-metadata' can produce a full table with columns for all supported languages.

---

### Localizing the screenshots

    dotnet run -- list-screenshots           # what this app has
    dotnet run -- export-screenshots         # App Store Connect -> Screenshots/<locale>/...
    dotnet run -- import-screenshots -n      # Screenshots/ -> App Store Connect, dry run first

#### What do I have?

`--locales` and `--display-types` expect Apple's own codes, and there is no way to guess which ones a given app uses:

    dotnet run -- list-screenshots

    locales of this version (12):

       locale       shots  display types
       de-DE            8  APP_IPHONE_67
       en-US           16  APP_IPHONE_67, APP_IPAD_PRO_3GEN_129

    display types in use (2):

       display type                     shots  locales  resolution
       APP_IPHONE_67                       96       12  1290x2796
       APP_IPAD_PRO_3GEN_129               24        3  2048x2732

Add `--all` to also see every locale the App Store supports and every display type the API knows, with `*` marking the ones this version already uses.

- 

    list-screenshots [--version <x.y.z>] [--all] [-v]

#### Downloading

    dotnet run -- export-screenshots

gives every locale its own folder:

    Screenshots/
      screenshots.csv
      en-US/
        APP_IPHONE_67/
          01_home.png
          02_editor.png
        APP_IPAD_PRO_3GEN_129/
          01_home.png
      de-DE/
        ...

The numeric prefix keeps the order the screenshots have in App Store Connect, and `screenshots.csv` maps every file back to its locale, display type, position and screenshot id.

`--layout flat` writes the same information into the file names instead, for image editors that cannot walk subfolders:

    Screenshots/
      en-US__APP_IPHONE_67__01_home.png
      de-DE__APP_IPHONE_67__01_home.png

`import-screenshots` reads both layouts, so pick whichever is easier to work with.

**About the image quality.** App Store Connect never returns the file that was uploaded. What the API exposes is an `imageAsset` template url pointing at Apple's image service:

    https://is1-ssl.mzstatic.com/image/thumb/.../{w}x{h}bb.{f}

The command asks that url for the asset's own width and height, so nothing is rescaled, and for `png`, which is lossless. The downloaded pixels are identical to the upload. The file itself is a re-encode though: the exact bytes, the file size and any embedded metadata are gone. Good enough for one edit round trip, not a substitute for keeping your design source files.

- 

    export-screenshots [<path-to-output-folder>] [--version <x.y.z>] [--locales <a,b,c>] [--display-types <a,b>] [--layout folders|flat] [--format png|jpg] [--overwrite] [-v]


    options:
    --version <x.y.z>            Export from this exact app store version instead of the editable one.
    --locales <a,b,c>            Only export these locales, e.g. 'en-US,de-DE'. Default is all of them.
    --display-types <a,b>        Only export these display types, e.g. 'APP_IPHONE_67'. Default is all.
    --layout <folders|flat>      One folder per locale (default), or everything in one folder with the
                                locale and display type in the file name.
    --format <png|jpg>           Image format to request. Default is 'png', which is lossless.
    --overwrite                  Re-download files that already exist, instead of skipping them.
    -v                           Include additional verbose output

#### Uploading back

Edit the files in place, keep the folder structure and the numeric prefixes, then:

    dotnet run -- import-screenshots -n      # see exactly what would happen
    dotnet run -- import-screenshots         # do it

By default every locale + display type you have local files for is **replaced**: the screenshots already in that set are deleted and the local ones uploaded in their place, in file name order. Sets you have no files for are left alone. `--keep` appends instead and deletes nothing.

App Store Connect does not accept an image in a single request. Every upload is a reservation: creating the `appScreenshot` returns a list of upload operations, each one a url plus the byte range to `PUT` to it, and only a final patch with `uploaded: true` and the md5 of the file hands the image over. The command does all of that per file.

Two things worth knowing:

- it writes to the **editable** version only, a released one does not accept changes. Pass `--version <x.y.z>` to pin a different one
- Apple validates the images **asynchronously**. A resolution that does not match the display type is reported on the version page in App Store Connect afterwards, not by this command

A locale that exists as a folder but not as a localization on the version is skipped with a warning — run `create-all-locales` first.

- 

    import-screenshots [<path-to-folder>] [--version <x.y.z>] [--locales <a,b,c>] [--display-types <a,b>] [--keep] [-n] [-v]


    options:
    --version <x.y.z>            Upload into this exact app store version instead of the editable one.
    --locales <a,b,c>            Only upload these locales. Default is every locale found in the folder.
    --display-types <a,b>        Only upload these display types. Default is every one found.
    --keep                       Append after the existing screenshots instead of replacing them.
    -n                           Dry run: print every deletion and upload, without writing.
    -v                           Include additional verbose output

---

### The header of the product page (iOS 27)

The wide video or picture on top of the product page. It lives in the app's **asset library**: a file is uploaded there once and then *placed* on the page. Place it in the **primary language** only: every language without a header of its own shows that one, as with screenshots.

    dotnet run -- list-headers                                # what Apple accepts, what the app has, which languages show it
    dotnet run -- import-header header.mp4 --poster 6.72 -n   # check the file, print every request, sent nowhere
    dotnet run -- import-header header.mp4 --poster 6.72      # upload, wait for Apple, place in the primary language
    dotnet run -- remove-headers -n                           # take it off every other language

    plan:

       [UPLOAD] header.mp4, 24.8 MB
       [POSTER] 00:00:06:43
       [PLACE]  en-US        DEFAULT_PROFILE

- **what a header must be** is read from Apple at every run, never from this tool. In January 2027: a video of 3840x1646, exactly 30 or 60 fps, 5 to 30 seconds, `.mp4` `.m4v` `.mov`, sound not required, or a `.png` of 3840x1646 or 5244x2950 without transparency; up to 500 MB, one per language
- a file that does not fit is refused before anything is sent. Videos are measured with `ffprobe`, a part of ffmpeg; without it only the type and the size of the file are checked, and the command says so
- `--poster` is the frame shown while the video does not play. Apple wants a timecode whose last part counts frames, so 6.72 seconds of a 60 fps video is `00:00:06:43`. The command converts seconds with the real frame rate of the file and prints the link to the poster Apple made: open it and check the frame
- **safe to run again.** A file with the same name and size that is already in the library is used, not uploaded twice; an interrupted upload is finished; a language that already shows the header is left alone
- a language that shows another header keeps it. With `--replace` the old one is taken off only after Apple has processed the new one, and is put back when the new one is refused. The old file stays in the library
- writes to the **editable** version only and submits nothing: the header goes to review together with its version
- the api key needs the role **Admin** or **App Manager**

- 

    list-headers [--version <x.y.z>] [--locales <a,b,c>] [-v]

    import-header <path-to-file> [--poster <seconds|HH:MM:SS:FF>] [--locales <a,b,c>] [--replace] [--name <reference name>] [--version <x.y.z>] [-n] [-v]

    remove-headers [--locales <a,b,c>] [--version <x.y.z>] [-n] [-v]


    options:
    --poster <time>              Seconds (6.72) or a timecode (00:00:06:43). Default is the frame Apple picks.
    --locales <a,b,c>            These languages, or "all". Default is the primary language
                                 (remove-headers: every language but the primary one).
    --replace                    Swap the header a language shows now for this one.
    --name <reference name>      The name in the asset library, seen only in App Store Connect. Default is the file name.
    --version <x.y.z>            Place it on this exact app store version instead of the editable one.
    -n                           Dry run: check everything and print every request, without writing.
    -v                           Include additional verbose output

To try the writing commands without touching the store, point the tool at a server of your own with the environment variable `ASC_BASE_URL`.

---

### The same three urls, in every language

App Store Connect keeps the **Privacy Policy, Support and Marketing url per language**, and fills in
none of them when you add a language. So the review refuses to start with a wall of one line per
language:

    The items below are required to start the review process:
    Greek - Privacy Policy URL - This field is required
    Polish - Privacy Policy URL - This field is required
    Korean - Privacy Policy URL - This field is required
    ... and twenty more

They are almost always the same url everywhere, so:

    dotnet run -- copy-urls -n     # what it would fill in
    dotnet run -- copy-urls

    -> source locale en-US
    -> privacy_policy_url   https://www.example.com/privacy
    -> support_url          https://www.example.com/terms
    -> marketing_url        https://www.example.com/

       [SET]  el         privacy_policy_url, support_url, marketing_url
       [SET]  pl         privacy_policy_url, support_url, marketing_url
       [KEEP] uk         marketing_url

- **a language that already has its own url keeps it.** A localized support page is a real thing and
  this must not quietly undo it. `--overwrite` to replace anyway
- a url the **source** language does not have is skipped for everyone, rather than cleared everywhere
- the Privacy Policy url lives on the **App Information** page and is not tied to a version, the
  other two live on the **app store version**. That is why this is one command and not two

Not `copy-promo`: that one carries text from the previous *version* into the new one. This one is
one *language* to the others, within the same version.

- 

    copy-urls [--from <locale>] [--fields privacy,support,marketing] [--overwrite] [--version <x.y.z>] [-n] [-v]


    options:
    --from <locale>              Copy from this language. Default is 'DefaultLocale', or en-US.
    --fields <a,b,c>             Copy only these: privacy, support, marketing. Default is all three.
    --overwrite                  Replace a url a language already has, instead of leaving it alone.
    --version <x.y.z>            Write to this exact app store version instead of the editable one.
    -n                           Dry run: print what would be copied, without writing anything.
    -v                           Include additional verbose output

---

### A new game: its id, and what is the same in every game

`list-apps` prints every app of the account with its id, the number `AppId` and `--app-id` want. Any profile answers the same:

    dotnet run -- list-apps

`copy-app-details` fills a new app from another one: the Privacy Policy, Support and Marketing url (default language only, then
`copy-urls`), the copyright, and the App Review contact. What the app already has stays, `--overwrite` replaces it. The contact is
never printed. Read the dry run first: a url with the name of the other game in it must not be copied.

    dotnet run -- copy-app-details --from-app 1234567890 -n
    dotnet run -- copy-app-details --from-app 1234567890

- 

    copy-app-details --from-app <app id> [--parts urls,copyright,contact] [--overwrite] [--version <x.y.z>] [-n] [-v]

---

### Everything that is not the store page: `locales`

    locales                            # which languages exist where
    locales export achievements        # achievement text out to a csv
    locales export iaps                # purchase text out to a csv
    locales import achievements        # the translated csv back in
    locales import iaps
    locales sync achievement-images    # give every language the primary language's image
    locales export achievement-images  # every achievement image into one folder
    locales import achievement-images  # redrawn images to every language of each achievement
    locales export events              # In-App Event texts out to a csv
    locales import events              # the translated csv back in, images copied, nothing reviewed
    locales submit                     # send what is waiting to review

`export-metadata` covers the store page. **Nothing covers the rest.** Game Center achievements and
In-App Purchase names stay in whatever language you typed them in, in every country — and the
purchase name is what the payment sheet shows *at the moment somebody pays*.

Run `locales <subcommand> --help` for the options of one subcommand.

#### `locales`

App Store Connect keeps **three independent language lists** for one app and never syncs them. This
prints all three side by side and names what is missing from where:

    app store page (50)   version 1.5.0:
            ar-SA
            ca
            ...

    in-app purchases (1)   29 product(s):
            en-US

    game center achievements (1)   73 achievement(s):
            en-US

    not everywhere (49):
            ar-SA      missing from: in-app purchases, game center achievements
            uk         missing from: in-app purchases, game center achievements

Read only. **There is no `locales add`, on purpose**: a language exists *because* text for it
exists, so adding a language and writing its text are the same thing. Add a column to the csv.

#### Exporting

    dotnet run -- locales export achievements
    dotnet run -- locales export iaps

    219 key(s) from 73 achievement(s), 3 language(s).

    filled in:
            en-US         219 of 219 key(s)
            uk              0 of 219 key(s)  <- empty, ready to translate

Same table `export-metadata` writes: one row per key, one column per language.

    "Key","Id","Shared Comments","English (United States)(en-US)","Ukrainian(uk)"
    "dragon.name","dragon.name","Game Center > 'Dragon' > Title. Max 30 characters.","Dragon Slayer","Вбивця Драконів"
    "dragon.before_earned_description","...","... Max 200 characters.","Defeat the dragon","Здолай дракона"
    "dragon.after_earned_description","...","... Max 200 characters.","You defeated it","Ти здолав його"

| what | rows per item | limits |
|---|---|---|
| achievement | `.name`, `.before_earned_description`, `.after_earned_description` | 30, 120, 120 |
| in-app purchase | `.name`, `.description` | 35, 55 |

- an achievement is keyed by its **vendor identifier**, a product by its **product id**. The key is
  split at the **last** dot, since a product id contains dots
- a language is identified by the **locale code in the trailing parentheses** of its column header,
  so `English (United States)(en-US)` and `en-US` mean the same thing. Adding a language is adding a
  column
- columns are ordered `SourceLocales` first, then everything already translated. Source locales only
  decide what comes **first**, never what is included — a source locale nothing is translated into
  still gets its empty column, because that column is the work
- `--locales en-US,uk` pins the columns for one run
- points, type, images and reference names are never exported and never change

`locales export iaps` is not `export-iaps`. That one writes the product definitions csv `create-iaps`
reads back: prices, one language, one row per product.

#### Importing

    dotnet run -- locales import achievements -n     # what would change, sent nowhere
    dotnet run -- locales import achievements        # for real

- **an empty cell means "not translated yet"** and is left alone. Nothing here can delete a translation
- **a value App Store Connect already has is not re-sent.** Re-running an unchanged csv writes nothing
- values are compared **trimmed**, so a text typed into the console with a stray leading space does
  not come back looking edited on every round trip
- a language that does not exist yet is created; `--no-create` skips them instead
- both take `-n` / `--dry-run`; `locales import iaps` also takes `--iap pack_one,pack_two`
- both take `--locales uk,de-DE` to send only some of the languages out of a full table, and
  `locales import achievements` takes `--achievement <id,id>` (vendor identifiers) the way
  `locales import iaps` takes `--iap`; everything else in the csv is left alone

The whole table is checked **before the first write goes out**, and a single bad value stops the run
with nothing sent:

    [VALIDATION] 1 values would be rejected by App Store Connect:

       description    com.example.pack_a [uk] is 85 characters, the limit is 55

    nothing was sent. Fix the table and run again,
    or pass --force to send everything that is valid and skip the values listed above.

Only **new** text is held to the limit. App Store Connect accepts more than its own console says, so
an export of a real catalog comes back with values already over the documented limit — refusing to
re-import what it just handed you would make a round trip impossible.

A localization needs **both** of its texts, so a new language that would end up with only one is
skipped with a warning rather than sent and rejected.

#### Achievement images

Every achievement language has **its own image**. App Store Connect will happily store a language
with text and no image, then keep it at `Prepare for Submission` forever and block the release with
a message that never mentions images.

So `locales import achievements` gives every language without one **the image of the primary
language**, in the same pass as the text. `--no-images` turns that off.

    dotnet run -- locales sync achievement-images -n

does only that, for languages added some other way, and `--overwrite` replaces an image that has
since been redrawn. The source is `DefaultLocale`, or `--from <locale>`.

There is no api for pointing two languages at one image and none for copying one, so the bytes are
downloaded once per achievement and uploaded to each language.

#### Redrawn achievement images: `export` / `import achievement-images`

    dotnet run -- locales export achievement-images      # every image into ./achievement-images
    # redraw the ones you want, keep the file names
    dotnet run -- locales import achievement-images -n   # check the files, list every language, sent nowhere
    dotnet run -- locales import achievement-images      # every language of each achievement gets the new one

One file per achievement, `<vendor_identifier>.png`, because one picture serves every language. The export
takes the image of `DefaultLocale` (or `--from`) at the asset's own size, as png, and writes an `images.csv`
next to the files: which language it came from, the uploaded file name, how many languages carry an image.

The import **replaces the image of every language** of each achievement that has a file:

- every file is checked before anything is sent, and one bad file refuses the whole run: png or jpeg with
  the matching extension, exactly **1024x1024**, **RGB or RGBA** colour (grayscale and palette pngs are
  refused), at least **72 ppi** where the file states it, one file per achievement and **no two identical
  images**. Transparency is fine: a round medallion with transparent corners is accepted and shown as is
  (Titan Souls' live achievement images are such RGBA pngs)
- a language holds one image, and creating a second one answers `409`, so the old image is deleted first.
  The first `409` of a run proves it, after that every language is delete-then-upload
- a file goes up as `<vendor_identifier>-<hash>.png`, so a language that already carries that name and
  size is skipped. A run that failed halfway sends only the rest when run again
- after the uploads every touched achievement is **read back**, and a language that does not show the new
  image is named
- `--achievement <id,id>` and `--locales uk,de-DE` narrow a run; an achievement with no file keeps its images

**A language of a live achievement shows its new image at once, without review**, the same as its text. No
achievement version is created and nothing is submitted. About 3 requests per language: 70 achievements
in 33 languages take a good part of an hour's request quota, the client waits out the `429`s on its own.

`--dir` moves the folder (`achievement-images` next to `config.json` by default).

#### In-App Events: `export` / `import events`

    dotnet run -- locales export events               # every event's texts out to EventTranslations.csv
    # translate the csv
    dotnet run -- locales import events -n            # what would change, sent nowhere
    dotnet run -- locales import events               # the languages, created or updated

Three rows per event, `<event_id>.name`, `<event_id>.short_description` and `<event_id>.long_description`,
one column per language. The event id is the `eventid` of the event url in App Store Connect. The limits
are **30**, **50** and **120** characters; the whole table is checked before the first write, as everywhere
else here.

An event keeps its images **per language**, so a language created through the api starts with none. The
import gives every language that lacks the event card or the details page image the one of the event's
primary language. Videos are not copied. `--no-media` leaves the images alone.

**Nothing goes to review.** An event is submitted from its own page in App Store Connect, and the import
never touches that. `--event <id|reference name>` limits both commands to some events.

#### New Game Center achievements and leaderboards: `create-game-center`

    dotnet run -- create-game-center -n                  # check both csvs against App Store Connect, print the plan
    dotnet run -- create-game-center                     # create what is missing, with every language in the texts csv
    dotnet run -- create-game-center --slug a,b          # only these rows

Two files next to `config.json`:

- `game-center-definitions.csv`: `slug` (becomes the reference name), `kind` (`achievement` | `leaderboard`),
  `vendor_id` (the id the game reports), and for an achievement `points` (1..100, at most 1000 in all) and
  `hidden` (`true` hides it until earned; repeatable is always false); for a leaderboard `score_sort` (`DESC` |
  `ASC`), `score_format` (`INTEGER`, `DECIMAL_POINT_1_PLACE`, `ELAPSED_TIME_SECOND`, `MONEY_DOLLAR`, ...),
  `submission_type` (`BEST_SCORE` | `MOST_RECENT_SCORE`) and optionally `score_min` + `score_max`. A classic
  leaderboard, no recurrence.
- `game-center-translations.csv`: the usual `locales` shape. Keys `<vendor_id>.name`,
  `.before_earned_description`, `.after_earned_description` for an achievement, `<vendor_id>.name` (and
  optionally `.formatter_suffix`, `.formatter_suffix_singular`) for a leaderboard. The default language must be
  there for every row.

A game that also ships on Google Play can take the Play Games ids as vendor ids (create on Play first, see the
Google tool's `create-games`), so the game code holds one id per item for both stores.

Both files are checked in full before the first request: vendor id characters, points and their total, unique
names per language and kind, a text for every required field. An item whose vendor id exists is never changed,
only its missing languages are added, so a run that stopped half way is run again. `--update-texts` also rewrites
the texts of languages an item already has where they differ from the texts csv (only the changed fields are sent);
it is the way to rename a leaderboard in every language. On a live item that change is live at once, no review. Everything stays *Prepare for
Submission*; achievement images are needed only before submitting (`locales import achievement-images`, `locales
sync achievement-images`), and nothing is submitted here.

#### A new In-App Event: `create-event`

    dotnet run -- create-event --spec event.json -n   # validates the spec, prints the plan
    dotnet run -- create-event --spec event.json      # creates the event, or updates the one with that reference name

The spec is one json object:

    {
      "referenceName": "v3-conquest-update",
      "badge": "MAJOR_UPDATE",
      "deepLink": "myapp://campaign",
      "purpose": "APPROPRIATE_FOR_ALL_USERS",
      "priority": "HIGH",
      "primaryLocale": "en-US",
      "publishStart": "2026-12-10T00:00:00+02:00",
      "eventStart": "2026-12-24T00:00:00+02:00",
      "eventEnd": "2027-01-23T00:00:00+02:00",
      "territories": "all",
      "name": "...", "short_description": "...", "long_description": "...",
      "card": "card-1920x1080.png", "details": "details-1080x1920.png"
    }

Image paths are relative to the spec. The card is 16:9 and at least 1920x1080, the details page 9:16 and at
least 1080x1920, both without alpha. Apple's rules are checked before the first write: publishing at most
14 days before the start, at most 31 days long, the text limits. `"territories": "all"` means every territory
App Store Connect knows. An event that already has images keeps them unless `--replace-media` is passed.

Then `locales import events --event <id>` adds the other languages and copies these images into them.
Nothing goes to review here either.

#### Dropping a language from the store page: `remove-locales`

    dotnet run -- remove-locales --locales bn-BD,hi,sl-SI --events             # the plan, nothing deleted
    dotnet run -- remove-locales --locales bn-BD,hi,sl-SI --events --confirm   # deletes

Deletes the editable version's localization of every named language (App Store Connect drops the App Info's
name and subtitle together with it) and, with `--events`, the language of every In-App Event. The app's primary
language is refused. Products and achievements keep their languages: that is `locales prune`.

#### Submitting

Nothing goes to review on its own. You normally import a few times before the text is right, and
review is the one step here that cannot be undone by running it again.

    dotnet run -- locales submit -n     # what is waiting
    dotnet run -- locales submit

    -> In-App Purchases...
       [SEND] com.example.pack_a
    -> Game Center achievements...
       [ADD]  dragon_slayer
    -> App store version...
       version 1.5.0
       [NEW]  review submission

**Three different things, three different mechanisms**, and no screen in App Store Connect puts them
together:

- an **In-App Purchase** gets its own submission, independent of any app version. Only products
  sitting in `READY_TO_SUBMIT` are sent, so running this twice is safe
- a language added to an **approved** product leaves the product `APPROVED`, so it is not sent unless you
  pass `--texts`. The api keeps reporting that language as `PREPARE_FOR_SUBMISSION` after it was sent
  (the console says 'Waiting for Review'), so run `--texts` once, not on every pass
- an **achievement** language added to a live achievement is **live the moment it is imported** -
  Game Center text is not reviewed. What does go through review is a *version* of an achievement: a
  new achievement, or one deliberately given a new version with `--achievement <vendor_id,...>`.
  Those are added to the open review submission (the console's draft) and **not sent**: press Submit
  in App Review in the console once the list looks right. A version, once made, cannot be deleted -
  only reviewed - so nothing here makes one on its own
- with **`--draft`** nothing is sent at all: the In-App Purchases and the app store version are added to
  that same open review submission too, so one Submit in the console sends the whole list. Made for a
  new app, whose first products Apple reviews only together with its first version:
  `locales submit --draft -n`, then without `-n`. Run it again whenever something new is ready
- a new **leaderboard** goes the same way as a new achievement (`--leaderboards`): its version in
  'Prepare for Submission' is added to the open review submission and **not sent**
- the **app store version** is added to the open review submission, or to a new one, and that
  submission is then submitted

`--iaps`, `--achievements`, `--leaderboards` and `--app` narrow it down; without any of them all four run.
Both imports also take `--submit`, which sends exactly what that run changed.

- 

    locales export achievements [--csv <path>] [--locales <code[,code...]>] [-v]
    locales export iaps [--csv <path>] [--locales <code[,code...]>] [--iap <id[,id...]>] [-v]


    options:
    --csv <path>                 Where to write the table. Default is the path from config.json
                                ('AchievementTranslationsFilePath' / 'IapTranslationsFilePath'),
                                then next to config.json, then the Desktop.
    --locales <code[,code...]>   Produce columns for exactly these locales, for this run only.
    -v                           Include additional verbose output

- 

    locales import achievements [--csv <path>] [--achievement <id[,id...]>] [--locales <code[,code...]>] [--force] [--no-create] [--no-images] [--submit] [-n] [-v]
    locales import iaps [--csv <path>] [--iap <id[,id...]>] [--locales <code[,code...]>] [--force] [--no-create] [--submit] [-n] [-v]


    options:
    --force                      Send everything that is valid, skipping only the rejected values.
    --no-create                  Do not create localizations for locales that do not exist yet.
    --no-images                  (achievements) Do not copy the primary language's image.
    --submit                     Send what this run changed to review afterwards.
    -n                           Dry run: print what would change, without writing.
    -v                           Include additional verbose output

- 

    locales sync achievement-images [--from <locale>] [--overwrite] [-n] [-v]
    locales export achievement-images [--dir <path>] [--from <locale>] [--achievement <id[,id...]>] [-v]
    locales import achievement-images [--dir <path>] [--achievement <id[,id...]>] [--locales <code[,code...]>] [-n] [-v]
    locales submit [--iaps] [--texts] [--achievements] [--leaderboards] [--app] [--draft] [--iap <id[,id...]>] [-n] [-v]

- 

    locales export events [--csv <path>] [--all-locales] [--locales <code[,code...]>] [--event <id|reference name[,...]>] [-v]
    locales import events [--csv <path>] [--event <id|reference name[,...]>] [--locales <code[,code...]>] [--force] [--no-create] [--no-media] [-n] [-v]

---

### Promotional Text and new versions

When you create a new app version, App Store Connect copies every text into it **except the Promotional Text**. For a couple of dozen languages that is a nightmare to redo by hand.

    dotnet run -- copy-promo

takes the Promotional Text of every locale from the previous version and writes it into the current, editable one. Locales that already have the same text are left alone.

- 

    copy-promo [--from <x.y.z>] [--version <x.y.z>] [-n] [-v]


    options:
    --from <x.y.z>               Copy from this exact app store version instead of the previous one.
    --version <x.y.z>            Copy into this exact app store version instead of the editable one.
    -n                           Dry run: print what would be copied, without writing anything.
    -v                           Include additional verbose output

---


