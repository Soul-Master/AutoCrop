# AutoCrop

AutoCrop is a WinUI 3 desktop app targeting .NET 10 on x64 Windows 10 version 2004 and later. It locates one or more straight-edged photos inside each JPEG or PNG source and exports the regions as individual files.

## Review and export

1. Select **Open folder** to scan the images directly inside that folder. The gallery shows every proposed crop on the corresponding thumbnail. Search by filename or filter by status to review large batches.
2. Select an image to inspect its boxes. Use **Show crop** to preview the chosen result. **Redraw**, **Add**, and the remove button change individual boxes. Select **Mark ready** after checking the edited or uncertain boxes.
3. Select **Export ready** to save all ready crops. The default destination is `AutoCrop Output` inside the source folder. Use **Output folder** to change it. Each crop gets its own numbered name, and export uses a new suffix if an output already exists.

Exports copy the selected pixels at their original dimensions. JPEG and PNG sources normally produce lossless PNG files. CMYK sources use ZIP-compressed TIFF to retain their native color channels. Before accepting an output, AutoCrop checks its decoded pixels and any embedded ICC profile against the source crop. PNG exports from JPEGs can be much larger than their sources. Export is local and leaves source files untouched.

The detector uses changes in edge detail and color to find outer boundaries and dividers between photos. Clean gutters provide the most reliable separation. Touching photos with a strong seam may be suggested for review. Weak seams, irregular layouts, rotated photos, and text embedded in a photo are outside reliable automatic extraction. Draw the required boxes manually when a boundary is missing. Files with EXIF rotation or mirroring are excluded from this POC.

## Build and test on Windows

Use a .NET 10 or newer SDK with the Windows SDK build tools available.

```powershell
dotnet build AutoCrop.slnx
dotnet test AutoCrop.Tests
dotnet run --project AutoCrop -- ./sample
dotnet publish AutoCrop -c Release --self-contained true
```

Run `AutoCrop.exe` from `AutoCrop/bin/Release/net10.0-windows10.0.19041.0/win-x64/publish`. Keep the other files in the publish folder alongside it when moving the app.
