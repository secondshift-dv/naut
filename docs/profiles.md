# Profiles

A Profile is the main way Naut gives a collection identity. It can represent a person, character, project, object, subject, or anything else you want to keep together.

## Profile identity

A Profile can have:

- a name, category, and tags;
- a Cover and optional Banner;
- favorite and rating state;
- a private note;
- related Profiles;
- a presentation Frame and layout;
- media attached to the Profile;
- an optional interactive 3D Figure when suitable model media is available.

## Cover and Banner

Cover and Banner are presentation choices, not replacements for the original media. Their framing can be adjusted in Customize, and they can be changed after import.

Video Banners can loop on the Profile surface when ready. Video hover presentation is intentionally brief and bounded.

Each Profile can retain an ordered collection of Banner alternatives. Use **Add as Banner** in Customize to prepare an additional eligible video without replacing the active choice. Choosing an active Banner, framing and effects is a preview until **Save**; **Cancel** discards those preview changes. When a selected Banner rendition is unavailable or requires repair, Naut falls back to a still image without discarding the saved selection.

A ready video Banner resumes after Profile/Customize header reflow. Active imports defer optional prefetch and keep the current presentation quality. An inactive window, Reduced Motion or measured memory pressure can switch the Banner to its static poster.

Changing Film, Glitter or Shimmer effects no longer tears down Banner playback. The 3D Figure occupies reserved space so Profile text and buttons do not overlap it, including with optional Profile packs. **Delete Profile always appears last**, below the Profile modules. Card rating stars and favorite hearts are filled, while Favorite Media is marked by a distinct outline Flame.

## Face-aware Profile suggestions

For applicable media, Naut can use [Face Intelligence](face-intelligence.md) to detect faces and compare compatible embeddings with locally confirmed identity samples.

A matching score can produce a **Profile candidate**, but a candidate is not the same thing as a confirmed identity. Explicit confirmation remains the durable decision. Confirmed face evidence can then participate in the relationship evidence Naut keeps between Profiles.

This design lets Naut assist with organization without silently treating a model suggestion as final truth.

## Media

Media Grid and the Profile media pickers show the current Vault filename, falling back to the source filename when a managed name is unavailable. Inspector keeps the source filename in Info. Copy filename uses the displayed name, and Show in folder opens the recorded Vault location. Opening an original uses the associated Windows application.

The image Inspector remembers your zoom, Fit, or Actual size setting for each image in the Profile. Model previews in the Inspector are static. Open the Profile's [3D Figure](figures.md) to rotate, pan, or zoom a model.

Use Ctrl-click or Shift-click to select media within the current page and apply bulk favorite changes. Open Quick Preview from the media context menu to browse adjacent items across pages using the original filter and sort. Use the left and right arrows at the edges of a slideshow to step through items manually. Slideshow supports shuffle, loop, fit/fill, transitions and optional model skipping; original videos play with audio, and closing the slideshow restores the Profile viewport. Removing a Favorite in Quick Preview keeps navigation available within the filtered collection.

## Editing, notes and removal

In Edit Profile, press Ctrl+S to save. The suggestions below the tag field show up to eight unselected tags, ranked by usage among published Profiles outside Trash. When you type, prefix matches come first.

Use **Edit details** for Profile identity fields. Names can include emoji. A rejected name leaves your edits open with the reason. Renaming without editing Overview preserves its latest saved text. Edit details retains concurrent changes to untouched fields and refuses conflicting changes to the same field while keeping your draft open. Private-note edits also check the original note. After an accepted rename, Naut updates managed filenames and any model package folder in the background. Managed NORMAL Profiles can mirror Overview and Private Note into readable UTF-8 files in the Vault. External changes are reviewed explicitly rather than silently overwriting Naut's catalog. Because these files are plaintext, protect the filesystem and Vault backup accordingly.

Deleting a Profile creates a recoverable **30-day Group Trash** entry for the Profile and its exclusively owned media. Media still used by another active Profile remains accessible; restoring a group preserves later decisions affecting shared media. Permanent deletion cannot be undone.

Recent media is off by default. Enable it in **Customize Profile → Layout**. A saved choice applies across Profile layouts. The **Favorites** filter in the media grid is saved per Profile and still applies after you reopen it or restart Naut.
