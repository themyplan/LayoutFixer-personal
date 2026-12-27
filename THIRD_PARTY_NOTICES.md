# Third-party notices

## Resources/en_50k.txt and Resources/fa_50k.txt

English and Persian word frequency lists from **FrequencyWords** by Hermit Dave
(https://github.com/hermitdave/FrequencyWords), files `content/2018/en/en_50k.txt` and `content/2018/fa/fa_50k.txt`,
derived from OpenSubtitles data.

Licensed under the Creative Commons Attribution-ShareAlike 4.0 International License
(https://creativecommons.org/licenses/by-sa/4.0/). The files are included unmodified.
The MIT license of this project does not apply to these files.

## windows/data/words.txt

Webster's Second International Dictionary word list (1934), in the public domain. It is the same
list macOS ships as `/usr/share/dict/words`, bundled for Windows, where no such list exists.

## promo/fonts

- **Inter** by Rasmus Andersson (https://rsms.me/inter/), licensed under the SIL Open Font License 1.1.
- **Vazirmatn** by Saber Rastikerdar (https://github.com/rastikerdar/vazirmatn), licensed under the SIL Open Font License 1.1.

Both are used only to render the demo video and are included unmodified, from the Fontsource packages.

## windows/data/ghalatyab-rules.json and windows/src/PersianRules.cs

Persian spelling and half-space rules from **Ghalatyab** by mallahyari
(https://github.com/mallahyari/ghalatyab), licensed under the MIT License.
The rule data file is included unmodified; PersianRules.cs is a C# port of
Ghalatyab's docs/fix.js. The rules were derived by Ghalatyab from counts in
Persian Wikipedia (CC BY-SA) checked against the Hazm and Lilak dictionaries;
see Ghalatyab's THIRD_PARTY.md for details.

## Typographic rules in windows/src/PersianRules.cs

The typographic rules (Arabic ي/ك, double spaces, space before punctuation,
Persian punctuation marks) follow **Persian-Typo-Fixer** and
**Persian-Typo-Desktop** by TheGreatAzizi
(https://github.com/TheGreatAzizi/Persian-Typo-Fixer,
https://github.com/TheGreatAzizi/Persian-Typo-Desktop), licensed under the
MIT License. Reimplemented in C#; no code copied verbatim.

The guess layer's dictionary is the fa_50k.txt frequency list above
(FrequencyWords, CC BY-SA 4.0), already shipped for layout detection.

## windows/data/hazm-words.dat

Persian word list from **Hazm** by Roshan Research
(https://github.com/roshan-research/hazm), via Ghalatyab's
`sources/hazm-words.dat`, licensed under the MIT License.
Included unmodified; used so valid Persian words are never
offered a guess correction.
