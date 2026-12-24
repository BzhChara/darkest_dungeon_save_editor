internal static partial class ContractSuite
{
    private static void RunUiContracts(string repositoryRoot)
    {
        var appSourceDirectory = Path.Combine(
            repositoryRoot,
            "src",
            "DarkestDungeonSaveEditor.App");
        var mainWindowXamlPath = Path.Combine(
            appSourceDirectory,
            "MainWindow.xaml");
        var mainWindowXaml = LoadLocalizedContractXaml(mainWindowXamlPath);
        var battleMapXamlPath = Path.Combine(
            appSourceDirectory,
            "BattleMapView.xaml");
        var battleMapXaml = LoadLocalizedContractXaml(battleMapXamlPath);
        var battleMapXamlText = File.ReadAllText(battleMapXamlPath) + Environment.NewLine +
            File.ReadAllText(Path.Combine(appSourceDirectory, "MapViewStyles.xaml"));
        var battleMapDesign = File.ReadAllText(Path.Combine(
            repositoryRoot,
            "docs",
            "battle-map-editor-design.md"));
        var appXamlPath = Path.Combine(
            repositoryRoot,
            "src",
            "DarkestDungeonSaveEditor.App",
            "App.xaml");
        var appXaml = LoadLocalizedContractXaml(appXamlPath);
        var appXamlText = File.ReadAllText(appXamlPath);
        var appProjectPath = Path.Combine(
            repositoryRoot,
            "src",
            "DarkestDungeonSaveEditor.App",
            "DarkestDungeonSaveEditor.App.csproj");
        var appProjectText = File.ReadAllText(appProjectPath);
        var themedDialogXamlPath = Path.Combine(
            repositoryRoot,
            "src",
            "DarkestDungeonSaveEditor.App",
            "ThemedDialog.xaml");
        var themedDialogXaml = LoadLocalizedContractXaml(themedDialogXamlPath);
        var dialogParchmentPath = Path.Combine(
            repositoryRoot,
            "src",
            "DarkestDungeonSaveEditor.App",
            "Assets",
            "dialog-parchment.png");
        var battleEncounterDialogPath = Path.Combine(
            appSourceDirectory,
            "BattleEncounterSelectionDialog.xaml");
        var battleEncounterDialog = LoadLocalizedContractXaml(battleEncounterDialogPath);
        var battleAttachmentDialogPath = Path.Combine(
            appSourceDirectory,
            "BattleRoomAttachmentSelectionDialog.xaml");
        var battleAttachmentDialog = LoadLocalizedContractXaml(battleAttachmentDialogPath);
        var presentationNamespace = mainWindowXaml.Root?.Name.Namespace ??
            throw new InvalidDataException("MainWindow.xaml has no root namespace.");
        var xamlName = System.Xml.Linq.XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml");
        Assert(
            !mainWindowXaml.Descendants()
                .Any(element => element.Attribute(xamlName)?.Value == "CatalogSummaryTextBlock"),
            "Keep the catalog summary out of the header.");
        Assert(
            mainWindowXaml.Descendants(presentationNamespace + "Run")
                .Any(run => run.Attribute("Text")?.Value == "{Binding GenerationMode, Mode=OneWay}") &&
            !mainWindowXaml.Descendants(presentationNamespace + "DataGridCheckBoxColumn").Any(),
            "Expose hero generation mode as a label.");
        Assert(
            mainWindowXaml.Descendants(presentationNamespace + "ComboBox")
                .Any(element => element.Attribute(
                    System.Xml.Linq.XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml"))?.Value == "HeroLevelComboBox"),
            "MainWindow must expose a hero level selector.");
        Assert(
            mainWindowXaml.Descendants(presentationNamespace + "TextBox")
                .Any(element => element.Attribute(
                    System.Xml.Linq.XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml"))?.Value == "LocalModDirectoryTextBox"),
            "MainWindow must expose a local Mod directory selector.");
        var pathTextBoxNames = new[]
        {
    "GameDirectoryTextBox",
    "WorkshopDirectoryTextBox",
    "LocalModDirectoryTextBox",
    "ProfileDirectoryTextBox"
};
        var pathTextBoxes = pathTextBoxNames
            .Select(name => mainWindowXaml.Descendants(presentationNamespace + "TextBox")
                .Single(element => element.Attribute(
                    System.Xml.Linq.XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml"))?.Value == name))
            .ToArray();
        Assert(
            pathTextBoxes.All(textBox => textBox.Attribute("Text") is null),
            "All path inputs must be empty before the user clicks automatic discovery.");
        Assert(
            pathTextBoxes[1].Attribute("ToolTip")?.Value.Contains("自动发现", StringComparison.Ordinal) == true &&
            pathTextBoxes[1].Attribute("ToolTip")?.Value.Contains("游戏所在的 Steam 库", StringComparison.Ordinal) == true,
            "The Workshop directory must communicate that the button derives its Steam library path.");
        Assert(
            mainWindowXaml.Descendants(presentationNamespace + "Run")
                .Any(run => run.Attribute("Text")?.Value == "{Binding LimitDisplay, Mode=OneWay}") &&
            mainWindowXaml.Descendants(presentationNamespace + "TextBlock")
                .Any(element => element.Attribute(xamlName)?.Value == "PreviewWarningTextBlock"),
            "Expose trinket limits and a separate warning area for previews.");
        System.Xml.Linq.XElement ReadNamedMainElement(string elementName, string name) => mainWindowXaml
            .Descendants(presentationNamespace + elementName)
            .Single(element => element.Attribute(xamlName)?.Value == name);
        var catalogGrid = mainWindowXaml.Root!.GetNamespaceOfPrefix("local")! + "CatalogDataGrid";
        System.Xml.Linq.XElement ReadCatalogGrid(string name) => mainWindowXaml.Descendants(catalogGrid)
            .Single(element => element.Attribute(xamlName)?.Value == name);
        var itemGridElement = ReadCatalogGrid("ItemGrid");
        var trinketGridElement = ReadCatalogGrid("TrinketGrid");
        var eventGridElement = ReadNamedMainElement("DataGrid", "EventGrid");
        var heroGridElement = ReadCatalogGrid("HeroGrid");
        Assert(new[] { itemGridElement, trinketGridElement, heroGridElement }.All(grid =>
                grid.Attribute("SelectionMode")?.Value == "Extended" &&
                grid.Attribute("Style")?.Value == "{StaticResource {x:Type DataGrid}}") &&
            eventGridElement.Attribute("SelectionMode")?.Value == "Single",
            "Only item, trinket and hero catalogs use extended selection, all retaining the DataGrid style.");
        var dataGridStyle = appXaml
            .Descendants(presentationNamespace + "Style")
            .Single(element => element.Attribute("TargetType")?.Value == "DataGrid");
        var xamlNamespace = System.Xml.Linq.XName.Get("Key", "http://schemas.microsoft.com/winfx/2006/xaml");
        var applicationResourceKeys = appXaml
            .Descendants()
            .Select(element => element.Attribute(xamlNamespace)?.Value)
            .Where(value => value is not null)
            .ToHashSet(StringComparer.Ordinal);
        var itemColumnHeaders = itemGridElement
            .Descendants()
            .Where(element => element.Name == presentationNamespace + "DataGridTextColumn" ||
                              element.Name == presentationNamespace + "DataGridCheckBoxColumn")
            .Select(element => element.Attribute("Header")?.Value)
            .ToArray();
        var trinketColumnHeaders = trinketGridElement
            .Descendants()
            .Where(element => element.Name == presentationNamespace + "DataGridTextColumn" ||
                              element.Name == presentationNamespace + "DataGridCheckBoxColumn")
            .Select(element => element.Attribute("Header")?.Value)
            .ToArray();
        var heroColumnHeaders = heroGridElement
            .Descendants()
            .Where(element => element.Name == presentationNamespace + "DataGridTextColumn" ||
                              element.Name == presentationNamespace + "DataGridCheckBoxColumn")
            .Select(element => element.Attribute("Header")?.Value)
            .ToArray();
        var itemEnglishColumn = itemGridElement
            .Descendants(presentationNamespace + "DataGridTextColumn")
            .Single(column => column.Attribute("Header")?.Value == "English");
        var heroSourceColumn = heroGridElement
            .Descendants(presentationNamespace + "DataGridTextColumn")
            .Single(column => column.Attribute("Header")?.Value == "来源");
        Assert(
                itemColumnHeaders.SequenceEqual(
                    new[] { "物品 ID", "中文名", "English", "当前数量", "来源" },
                    StringComparer.Ordinal) &&
            trinketColumnHeaders.SequenceEqual(
                new[] { "饰品 ID", "中文名", "English", "来源" },
                StringComparer.Ordinal) &&
            heroColumnHeaders.SequenceEqual(
                new[] { "职业 ID", "中文名", "English", "来源", "等级范围" },
                StringComparer.Ordinal) &&
            heroSourceColumn.Attribute("Width")?.Value == "2*" &&
            heroSourceColumn.Attribute("MinWidth")?.Value == "180" &&
            itemEnglishColumn.Attribute("CellStyle") is null &&
            itemEnglishColumn.Attribute("HeaderStyle") is null &&
            heroSourceColumn.Attribute("CellStyle") is null &&
            heroSourceColumn.Attribute("HeaderStyle") is null &&
            new[] { itemGridElement, trinketGridElement, heroGridElement }
                .All(grid => grid.Attribute("CellStyle") is null && grid.Attribute("RowStyle") is null) &&
            ReadStyleSetter(dataGridStyle, "HorizontalContentAlignment") == "Stretch" &&
            ReadStyleSetter(dataGridStyle, "VerticalContentAlignment") == "Top" &&
                itemGridElement.Descendants(presentationNamespace + "DataGridTextColumn")
                    .All(column => column.Attribute("ElementStyle")?.Value == "{StaticResource DataGridTextElementStyle}") &&
            trinketGridElement.Descendants(presentationNamespace + "DataGridTextColumn")
                .All(column => column.Attribute("ElementStyle")?.Value == "{StaticResource DataGridTextElementStyle}") &&
            heroGridElement.Descendants(presentationNamespace + "DataGridTextColumn")
                .All(column => column.Attribute("ElementStyle")?.Value == "{StaticResource DataGridTextElementStyle}"),
                "The item, trinket, and hero catalogs must keep only user-relevant columns, avoid special-case separators at the two specified boundaries, and use vertically centered ellipsized text.");
        Assert(
            applicationResourceKeys.Contains("CardStyle") &&
            applicationResourceKeys.Contains("PrimaryButtonStyle") &&
            applicationResourceKeys.Contains("GoldButtonStyle") &&
            applicationResourceKeys.Contains("PanelHeaderStyle") &&
            applicationResourceKeys.Contains("RedPanelHeaderStyle") &&
            applicationResourceKeys.Contains("OlivePanelHeaderStyle") &&
            applicationResourceKeys.Contains("LogTextBoxStyle"),
            "Keep the editor shell styles available.");
        var mainWindowRoot = mainWindowXaml.Root
            ?? throw new InvalidDataException("MainWindow.xaml has no root element.");
        var appTextureBrush = appXaml
            .Descendants(presentationNamespace + "ImageBrush")
            .Single(element => element.Attribute(xamlNamespace)?.Value == "AppTextureBrush");
        System.Xml.Linq.XElement ReadAppStyle(string key) => appXaml
            .Descendants(presentationNamespace + "Style")
            .Single(element => element.Attribute(xamlNamespace)?.Value == key);
        string? ReadStyleSetter(System.Xml.Linq.XElement style, string property) => style
            .Elements(presentationNamespace + "Setter")
            .SingleOrDefault(element => element.Attribute("Property")?.Value == property)
            ?.Attribute("Value")
            ?.Value;
        bool HasOnlySquareCorners(params System.Xml.Linq.XDocument[] documents) => documents
            .SelectMany(document => document.Descendants())
            .All(element =>
                element.Attribute("CornerRadius") is not { } cornerRadiusAttribute ||
                cornerRadiusAttribute.Value == "0") &&
            documents
                .SelectMany(document => document.Descendants(presentationNamespace + "Setter"))
                .All(setter =>
                    setter.Attribute("Property")?.Value != "CornerRadius" ||
                    setter.Attribute("Value")?.Value == "0");
        bool HasGamePanelWindowFrame(System.Xml.Linq.XDocument document)
        {
            var rootGrid = document.Root?.Element(presentationNamespace + "Grid");
            var outerFrame = rootGrid?.Elements(presentationNamespace + "Border").SingleOrDefault();
            var innerFrame = outerFrame?.Element(presentationNamespace + "Border");
            return outerFrame?.Attribute("Margin")?.Value == "8" &&
                   outerFrame.Attribute("BorderBrush")?.Value == "{StaticResource GoldDarkBrush}" &&
                   outerFrame.Attribute("BorderThickness")?.Value == "1" &&
                   innerFrame?.Attribute("Margin")?.Value == "3" &&
                   innerFrame.Attribute("BorderBrush")?.Value == "#4B5351" &&
                   innerFrame.Attribute("BorderThickness")?.Value == "1";
        }
        string ReadAppColor(string key) => appXaml
            .Descendants(presentationNamespace + "Color")
            .Single(element => element.Attribute(xamlNamespace)?.Value == key)
            .Value
            .Trim();
        Assert(
            mainWindowRoot.Attribute("Background")?.Value == "{StaticResource AppTextureBrush}" &&
            mainWindowRoot.Attribute("Foreground")?.Value == "{StaticResource TextPrimaryBrush}" &&
            mainWindowRoot.Attribute("FontFamily")?.Value == "{local:Font Body}" &&
            mainWindowRoot.Attribute("FontSize")?.Value == "14" &&
            applicationResourceKeys.Contains("AppTextureBrush") &&
                appTextureBrush.Attribute("Stretch")?.Value == "UniformToFill" &&
                appTextureBrush.Attribute("TileMode") is null &&
                ReadAppColor("SurfaceColor") == "#D80A0A09" &&
                mainWindowRoot.Element(presentationNamespace + "Grid")?
                    .Element(presentationNamespace + "Border")?
                    .Attribute("Background")?.Value == "#90050505" &&
            appProjectText.Contains("<Resource Include=\"Assets\\charcoal-cloth.png\"", StringComparison.Ordinal) &&
            File.Exists(Path.Combine(
                repositoryRoot,
                "src",
                "DarkestDungeonSaveEditor.App",
                "Assets",
                "charcoal-cloth.png")),
            "The themed shell must set its texture, foreground, game-matched Simplified Chinese body font, and package the original texture asset.");
        var titleAtlasPath = Path.Combine(
            repositoryRoot,
            "src",
            "DarkestDungeonSaveEditor.App",
            "Assets",
            "darkest-dungeon-title-atlas.png");
        var titleLoopPath = Path.Combine(
            repositoryRoot,
            "src",
            "DarkestDungeonSaveEditor.App",
            "Assets",
            "dd-title-logo-loop.png");
        var applicationIconPath = Path.Combine(
            repositoryRoot,
            "src",
            "DarkestDungeonSaveEditor.App",
            "Assets",
            "save-editor.ico");
        var titleLoopSize = ReadPngSize(titleLoopPath);
        var titleLoopSha256 = ComputeSha256(titleLoopPath);
        var titleLoopBitmap = LoadBgra32(titleLoopPath);
        var titleLoopAnchorPixels = Enumerable.Range(0, 120)
            .Select(frameIndex =>
            {
                var frameX = frameIndex % 10 * 320;
                var frameY = frameIndex / 10 * 100;
                return (
                    OuterAntialiasedOutline: ReadPixel(titleLoopBitmap, frameX + 21, frameY + 37),
                    SmokeMotion: ReadPixel(titleLoopBitmap, frameX + 100, frameY + 28),
                    FlameMotion: ReadPixel(titleLoopBitmap, frameX + 158, frameY + 30),
                    LowerLeftTitle: ReadPixel(titleLoopBitmap, frameX + 109, frameY + 69),
                    LowerTorchHandle: ReadPixel(titleLoopBitmap, frameX + 154, frameY + 82),
                    LowerRightTitle: ReadPixel(titleLoopBitmap, frameX + 208, frameY + 69),
                    LeftRedOutline: ReadPixel(titleLoopBitmap, frameX + 116, frameY + 51),
                    RightRedOutline: ReadPixel(titleLoopBitmap, frameX + 191, frameY + 42));
            })
            .ToArray();
        var stableOuterOutlinePixels = titleLoopAnchorPixels
            .Select(frame => frame.OuterAntialiasedOutline)
            .Distinct()
            .ToArray();
        var distinctSmokeMotionFrames = titleLoopAnchorPixels
            .Select(frame => frame.SmokeMotion)
            .Distinct()
            .Count();
        var distinctFlameMotionFrames = titleLoopAnchorPixels
            .Select(frame => frame.FlameMotion)
            .Distinct()
            .Count();
        Assert(
            mainWindowRoot.Attribute("Icon")?.Value == "Assets/save-editor.ico" &&
            appProjectText.Contains("<ApplicationIcon>Assets\\save-editor.ico</ApplicationIcon>", StringComparison.Ordinal) &&
            appProjectText.Contains("<Resource Include=\"Assets\\save-editor.ico\"", StringComparison.Ordinal) &&
            appProjectText.Contains("<Resource Include=\"Assets\\darkest-dungeon-title-atlas.png\"", StringComparison.Ordinal) &&
            appProjectText.Contains("<Resource Include=\"Assets\\dd-title-logo-loop.png\"", StringComparison.Ordinal) &&
            File.Exists(applicationIconPath) &&
            new FileInfo(applicationIconPath).Length > 0 &&
            File.Exists(titleAtlasPath) &&
            new FileInfo(titleAtlasPath).Length > 0 &&
            File.Exists(titleLoopPath) &&
            new FileInfo(titleLoopPath).Length > 3_000_000 &&
            titleLoopSize == (3200, 1200) &&
            titleLoopSha256 == "BD86502DBEFB8C02D5CF59E6D2FDA3B9C92985D44C4138586A256BE58AE082C1",
            "The executable icon, source title atlas, and target-resolution pre-rendered original title loop must be packaged as application resources.");
        Assert(
            stableOuterOutlinePixels.Length == 1 &&
            stableOuterOutlinePixels[0] == (R: (byte)255, G: (byte)43, B: (byte)0, A: (byte)32) &&
            distinctSmokeMotionFrames >= 90 &&
            distinctFlameMotionFrames >= 100 &&
            titleLoopAnchorPixels.All(frame =>
                IsStraightAlphaRedEdge(frame.OuterAntialiasedOutline) &&
                IsOpaqueDark(frame.LowerLeftTitle, 16) &&
                IsOpaqueDark(frame.LowerTorchHandle, 8) &&
                IsOpaqueDark(frame.LowerRightTitle, 16) &&
                IsRedOutline(frame.LeftRedOutline, 195, 240) &&
                IsRedOutline(frame.RightRedOutline, 205, 250)),
            "Every title-loop frame must keep a stable straight-alpha outer wordmark edge while retaining varied smoke and flame motion, complete black title interiors, the dark torch handle, and original red outlines; flame-synchronized outline opacity, animation freezing, crossed region triangles, double alpha multiplication, and artificial brightening must not alter the editor logo style.");
        var titleLogoImage = ReadNamedMainElement("Image", "TitleLogoImage");
        Assert(
            titleLogoImage.Attribute("Width")?.Value == "320" &&
            titleLogoImage.Attribute("Height")?.Value == "100" &&
            titleLogoImage.Attribute("Stretch")?.Value == "Uniform" &&
            titleLogoImage.Attribute("RenderOptions.BitmapScalingMode")?.Value == "HighQuality" &&
            titleLogoImage.Parent?.Attribute("Width")?.Value == "320" &&
            titleLogoImage.Parent?.Attribute("Height")?.Value == "100" &&
            mainWindowXaml.Descendants(presentationNamespace + "RowDefinition")
                .First().Attribute("Height")?.Value == "124" &&
            titleLogoImage.Attribute("Loaded")?.Value == "TitleLogoImage_Loaded" &&
            titleLogoImage.Attribute("Unloaded")?.Value == "TitleLogoImage_Unloaded" &&
            titleLogoImage.Attribute("SnapsToDevicePixels")?.Value == "True" &&
            !titleLogoImage.Descendants(presentationNamespace + "DropShadowEffect").Any() &&
            !mainWindowXaml.Descendants()
                .Any(element => element.Attribute(xamlNamespace + "Name")?.Value == "TitleLogoContrastOverlay") &&
            !mainWindowXaml.Descendants(presentationNamespace + "Border")
                .Any(border => border.Attribute("Background")?.Value == "#9A211E" &&
                               border.Attribute("Grid.Column")?.Value == "0") &&
            !appXaml.Descendants(presentationNamespace + "BitmapImage")
                .Any(image => image.Attribute(xamlNamespace)?.Value?.StartsWith("TitleFire", StringComparison.Ordinal) == true) &&
            !mainWindowXaml.Descendants(presentationNamespace + "TextBlock")
                .Any(textBlock => textBlock.Attribute("Text")?.Value == "祖宅档案台"),
            "The animated header needs the frame area, load and unload handlers and unshaded title artwork.");
        var pageTitleStyle = ReadAppStyle("PageTitleStyle");
        var panelHeaderStyle = ReadAppStyle("PanelHeaderStyle");
        var logTextBoxStyle = ReadAppStyle("LogTextBoxStyle");
        Assert(
            ReadStyleSetter(pageTitleStyle, "FontFamily") == "{local:Font Heading}" &&
            ReadStyleSetter(panelHeaderStyle, "FontFamily") == "{local:Font Heading}" &&
            ReadStyleSetter(logTextBoxStyle, "FontFamily") == "{local:Font Body}" &&
            applicationResourceKeys.Contains("StoneBandBrush") &&
            applicationResourceKeys.Contains("RedBandBrush") &&
            applicationResourceKeys.Contains("BandVignetteBrush") &&
            !appXaml.Descendants(presentationNamespace + "DropShadowEffect").Any() &&
            HasOnlySquareCorners(appXaml, mainWindowXaml, themedDialogXaml),
            "The UI must use the game's SimSun/SimHei Simplified Chinese mapping, weathered band resources, and square shadow-free panel geometry.");
        Assert(
            mainWindowRoot.Attribute("MinWidth")?.Value == "1120" &&
            mainWindowRoot.Attribute("MinHeight")?.Value == "720" &&
            HasGamePanelWindowFrame(mainWindowXaml),
            "The main editor must retain its supported minimum viewport and the gold/steel square double frame.");
        Assert(
            ContrastRatio(ReadAppColor("TextPrimaryColor"), ReadAppColor("AppBackgroundColor")) >= 12 &&
            ContrastRatio(ReadAppColor("TextSecondaryColor"), ReadAppColor("SurfaceInsetColor")) >= 8 &&
            ContrastRatio(ReadAppColor("GoldColor"), ReadAppColor("SurfaceRaisedColor")) >= 6 &&
            ContrastRatio(ReadAppColor("TextDisabledColor"), ReadAppColor("DisabledSurfaceColor")) >= 6 &&
            !appXamlText.Contains("Property=\"Opacity\" Value=\"0.62\"", StringComparison.Ordinal) &&
            !appXamlText.Contains("Property=\"Opacity\" Value=\"0.64\"", StringComparison.Ordinal) &&
            !appXamlText.Contains(
                "TargetName=\"InnerChrome\" Property=\"Background\" Value=\"{StaticResource SurfaceHoverBrush}\"",
                StringComparison.Ordinal),
            "Primary, secondary, gold, and disabled UI text must retain high contrast without dimming the whole control.");
        Assert(
            applicationResourceKeys.Contains("ScrollBarThumbStyle") &&
            applicationResourceKeys.Contains("VerticalScrollBarTemplate") &&
            applicationResourceKeys.Contains("HorizontalScrollBarTemplate") &&
            appXamlText.Split("x:Name=\"PART_Track\"", StringSplitOptions.None).Length == 3 &&
            appXamlText.Contains("TargetType=\"ScrollBar\"", StringComparison.Ordinal),
            "Vertical and horizontal scroll bars must use the themed track and thumb resources instead of the system template.");
        var comboBoxStyle = appXaml
            .Descendants(presentationNamespace + "Style")
            .Single(element =>
                element.Attribute("TargetType")?.Value == "ComboBox" &&
                element.Attribute(xamlNamespace) is null);
        var modernTextBoxStyle = ReadAppStyle("ModernTextBoxStyle");
        var textBoxTriggers = modernTextBoxStyle
            .Descendants(presentationNamespace + "Trigger")
            .ToArray();
        Assert(
            comboBoxStyle.Descendants(presentationNamespace + "Popup")
                .Any(element => element.Attribute(xamlName)?.Value == "PART_Popup") &&
            comboBoxStyle.Descendants(presentationNamespace + "ToggleButton")
                .Any(element => element.Attribute(xamlName)?.Value == "DropDownToggle") &&
            comboBoxStyle.Descendants(presentationNamespace + "Border")
                .Any(element => element.Attribute(xamlName)?.Value == "DropDownBorder") &&
            comboBoxStyle.Descendants(presentationNamespace + "TextBlock")
                .Any(element => element.Attribute("Text")?.Value == "选择") &&
            ReadStyleSetter(comboBoxStyle, "BorderThickness") == "1" &&
            ReadStyleSetter(modernTextBoxStyle, "BorderThickness") == "1" &&
            !comboBoxStyle.Descendants(presentationNamespace + "Trigger")
                .Any(trigger => trigger.Attribute("Property")?.Value == "IsKeyboardFocusWithin") &&
            textBoxTriggers.Any(trigger =>
                trigger.Attribute("Property")?.Value == "IsMouseOver" &&
                trigger.Attribute("Value")?.Value == "True") &&
            !textBoxTriggers.Any(trigger => trigger.Attribute("Property")?.Value == "IsKeyboardFocused") &&
            !textBoxTriggers.SelectMany(trigger => trigger.Descendants(presentationNamespace + "Setter"))
                .Any(setter => setter.Attribute("Property")?.Value == "BorderThickness") &&
            !comboBoxStyle.DescendantsAndSelf()
                .SelectMany(element => element.Attributes("Background"))
                .Any(attribute => attribute.Value.Equals("White", StringComparison.OrdinalIgnoreCase) ||
                                  attribute.Value.Equals("#FFFFFF", StringComparison.OrdinalIgnoreCase)),
            "Text and hero-level fields must retain fixed one-pixel geometry, show gold only while hovered, and use the custom dark ComboBox popup without a retained focus frame.");
        var modernButtonStyle = ReadAppStyle("ModernButtonStyle");
        var buttonTriggers = modernButtonStyle
            .Descendants(presentationNamespace + "Trigger")
            .ToArray();
        var pressedButtonTrigger = buttonTriggers
            .Single(trigger =>
                trigger.Attribute("Property")?.Value == "IsPressed" &&
                trigger.Attribute("Value")?.Value == "True");
        Assert(
            buttonTriggers.Any(trigger =>
                trigger.Attribute("Property")?.Value == "IsMouseOver" &&
                trigger.Attribute("Value")?.Value == "True") &&
            !buttonTriggers.Any(trigger => trigger.Attribute("Property")?.Value == "IsKeyboardFocused") &&
            !pressedButtonTrigger.Descendants(presentationNamespace + "Setter")
                .Any(setter => setter.Attribute("Property")?.Value is "Opacity" or "BorderThickness"),
            "Buttons must use gold only while hovered; pressing or retained keyboard focus must not resize, fade, or leave a gold click state behind.");
        var dataGridCellStyle = appXaml
            .Descendants(presentationNamespace + "Style")
            .Single(element =>
                element.Attribute("TargetType")?.Value == "DataGridCell" &&
                element.Attribute(xamlNamespace) is null);
        var dataGridRowStyle = appXaml
            .Descendants(presentationNamespace + "Style")
            .Single(element =>
                element.Attribute("TargetType")?.Value == "DataGridRow" &&
                element.Attribute(xamlNamespace) is null);
        var dataGridCellChrome = dataGridCellStyle
            .Descendants(presentationNamespace + "Border")
            .Single(element => element.Attribute(xamlName)?.Value == "CellChrome");
        var dataGridHeaderStyle = appXaml
            .Descendants(presentationNamespace + "Style")
            .Single(element =>
                element.Attribute("TargetType")?.Value == "DataGridColumnHeader" &&
                element.Attribute(xamlNamespace) is null);
        var dataGridHeaderTemplate = dataGridHeaderStyle
            .Descendants(presentationNamespace + "ControlTemplate")
            .Single(element => element.Attribute("TargetType")?.Value == "DataGridColumnHeader");
        var dataGridHeaderLeadingSeparator = dataGridHeaderTemplate
            .Descendants(presentationNamespace + "Rectangle")
            .Single(element => element.Attribute(xamlName)?.Value == "HeaderLeadingSeparator");
        var dataGridHeaderBottomSeparator = dataGridHeaderTemplate
            .Descendants(presentationNamespace + "Rectangle")
            .Single(element => element.Attribute(xamlName)?.Value == "HeaderBottomSeparator");
        var dataGridHeaderSortArrow = dataGridHeaderTemplate
            .Descendants(presentationNamespace + "Path")
            .Single(element => element.Attribute(xamlName)?.Value == "SortArrow");
        var dataGridHeaderGrippers = dataGridHeaderTemplate
            .Descendants(presentationNamespace + "Thumb")
            .Where(element => element.Attribute(xamlName)?.Value is
                "PART_LeftHeaderGripper" or "PART_RightHeaderGripper")
            .ToArray();
        Assert(
            ReadStyleSetter(dataGridCellStyle, "VerticalContentAlignment") == "Center" &&
            ReadStyleSetter(dataGridStyle, "GridLinesVisibility") == "All" &&
            ReadStyleSetter(dataGridStyle, "UseLayoutRounding") == "True" &&
            ReadStyleSetter(dataGridStyle, "FocusVisualStyle") == "{x:Null}" &&
            !string.IsNullOrWhiteSpace(ReadStyleSetter(dataGridStyle, "VerticalGridLinesBrush")) &&
            ReadStyleSetter(dataGridCellStyle, "Foreground") == "{StaticResource TextPrimaryBrush}" &&
            ReadStyleSetter(dataGridCellStyle, "BorderBrush") == "Transparent" &&
            ReadStyleSetter(dataGridCellStyle, "BorderThickness") == "0" &&
            ReadStyleSetter(dataGridCellStyle, "FocusVisualStyle") == "{x:Null}" &&
            ReadStyleSetter(dataGridRowStyle, "BorderThickness") == "0" &&
            ReadStyleSetter(dataGridRowStyle, "FocusVisualStyle") == "{x:Null}" &&
            dataGridCellChrome.Attribute("BorderBrush") is null &&
            dataGridCellChrome.Attribute("BorderThickness") is null &&
            dataGridCellStyle.Descendants(presentationNamespace + "ContentPresenter")
                .Any(element => element.Attribute("VerticalAlignment")?.Value == "Center") &&
            ReadStyleSetter(dataGridHeaderStyle, "VerticalContentAlignment") == "Center" &&
            ReadStyleSetter(dataGridHeaderStyle, "HorizontalContentAlignment") == "Center" &&
            ReadStyleSetter(dataGridHeaderStyle, "SnapsToDevicePixels") == "True" &&
            ReadStyleSetter(dataGridHeaderStyle, "UseLayoutRounding") == "True" &&
            dataGridHeaderLeadingSeparator.Attribute("Width")?.Value == "1" &&
            dataGridHeaderLeadingSeparator.Attribute("HorizontalAlignment")?.Value == "Left" &&
            dataGridHeaderLeadingSeparator.Attribute("Fill")?.Value == "{TemplateBinding BorderBrush}" &&
            dataGridHeaderBottomSeparator.Attribute("Height")?.Value == "1" &&
            dataGridHeaderBottomSeparator.Attribute("VerticalAlignment")?.Value == "Bottom" &&
            dataGridHeaderSortArrow.Attribute("HorizontalAlignment")?.Value == "Right" &&
            dataGridHeaderSortArrow.Attribute("VerticalAlignment")?.Value == "Top" &&
            dataGridHeaderSortArrow.Attribute("Margin")?.Value == "0,3,3,0" &&
            dataGridHeaderGrippers.Length == 2 &&
            dataGridHeaderGrippers.All(element =>
                element.Attribute("Style")?.Value ==
                "{StaticResource DataGridColumnHeaderGripperStyle}") &&
            dataGridHeaderTemplate.Descendants(presentationNamespace + "Trigger")
                .Count(trigger => trigger.Attribute("Property")?.Value == "SortDirection") == 2 &&
            applicationResourceKeys.Contains("DataGridTextElementStyle") &&
            dataGridCellStyle.Descendants(presentationNamespace + "Trigger")
                .Any(trigger =>
                    trigger.Attribute("Property")?.Value == "IsSelected" &&
                    trigger.Attribute("Value")?.Value == "True" &&
                    trigger.Descendants(presentationNamespace + "Setter")
                        .Any(setter =>
                            setter.Attribute("Property")?.Value == "Foreground" &&
                            setter.Attribute("Value")?.Value == "#FFF8EC")) &&
            dataGridRowStyle.Descendants(presentationNamespace + "Trigger")
                .Any(trigger =>
                    trigger.Attribute("Property")?.Value == "IsSelected" &&
                    trigger.Attribute("Value")?.Value == "True" &&
                    trigger.Descendants(presentationNamespace + "Setter")
                        .Any(setter =>
                            setter.Attribute("Property")?.Value == "Background" &&
                            setter.Attribute("Value")?.Value == "#5D1718")) &&
            !dataGridRowStyle.Descendants(presentationNamespace + "Trigger")
                .Where(trigger => trigger.Attribute("Property")?.Value == "IsSelected")
                .SelectMany(trigger => trigger.Descendants(presentationNamespace + "Setter"))
                .Any(setter => setter.Attribute("Property")?.Value is "BorderBrush" or "BorderThickness") &&
            !dataGridCellStyle.Descendants(presentationNamespace + "Trigger")
                .Any(trigger => trigger.Attribute("Property")?.Value == "IsKeyboardFocusWithin"),
            "Catalog body rows must use automatic DataGrid gridlines without rendering the control's default gray cell border; selection uses only the shared red row fill. Every header draws the same leading separator, text stays centered, and resize/sort behavior remains available.");
        var tabItemStyle = appXaml
            .Descendants(presentationNamespace + "Style")
            .Single(element =>
                element.Attribute("TargetType")?.Value == "TabItem" &&
                element.Attribute(xamlNamespace) is null);
        var catalogTabHeaderPanel = appXaml
            .Descendants(presentationNamespace + "Grid")
            .Single(element => element.Attribute(xamlName)?.Value == "HeaderPanel");
        var tabHeaderPresenter = tabItemStyle
            .Descendants(presentationNamespace + "ContentPresenter")
            .Single(element => element.Attribute("ContentSource")?.Value == "Header");
        Assert(
            appXaml.Descendants(presentationNamespace + "ContentPresenter")
                .Any(element => element.Attribute(xamlName)?.Value == "PART_SelectedContentHost") &&
            ReadStyleSetter(tabItemStyle, "MinHeight") == "42" &&
            ReadStyleSetter(tabItemStyle, "Margin") == "0" &&
            ReadStyleSetter(tabItemStyle, "HorizontalContentAlignment") == "Stretch" &&
            ReadStyleSetter(tabItemStyle, "VerticalContentAlignment") == "Stretch" &&
            tabHeaderPresenter.Attribute("HorizontalAlignment")?.Value == "Center" &&
            tabHeaderPresenter.Attribute("VerticalAlignment")?.Value == "Center" &&
            catalogTabHeaderPanel.Descendants(presentationNamespace + "ColumnDefinition").Count() == 6 &&
            catalogTabHeaderPanel.Descendants(presentationNamespace + "ColumnDefinition").All(column => column.Attribute("Width")?.Value == "*") &&
            catalogTabHeaderPanel.Attribute("Margin")?.Value == "0,0,0,5" &&
            !tabItemStyle.Descendants(presentationNamespace + "Trigger")
                .Any(trigger => trigger.Attribute("Property")?.Value == "IsKeyboardFocused") &&
            mainWindowXaml.Descendants(presentationNamespace + "TabItem").Take(4)
                .Select(tabItem => tabItem.Elements().Single())
                .SequenceEqual(new[] { itemGridElement, trinketGridElement, eventGridElement, heroGridElement }) &&
            ReadNamedMainElement("TabItem", "BattleTab")
                .Elements(presentationNamespace + "Grid").Single().Elements().Select(element => element.Name.LocalName)
                .SequenceEqual(new[] { "BattleMapView", "QuestBoardPreview" }) &&
            ReadNamedMainElement("TabItem", "RosterTab").Elements().Single().Name.LocalName == "HeroRosterPanel",
            "The four catalogs, town/raid workspace and roster must share the full width with centered headers.");
        var catalogTabHeaders = mainWindowXaml
            .Descendants(presentationNamespace + "TabItem")
            .Select(tab => tab.Attribute("Header")?.Value)
            .ToArray();
        var showUnusedItemsCheckBox = ReadNamedMainElement("CheckBox", "ShowUnusedItemsCheckBox");
        Assert(
            catalogTabHeaders.SequenceEqual(
                new[] { "物品", "饰品", "事件", "马车", "人物", "战斗" },
                StringComparer.Ordinal) &&
            showUnusedItemsCheckBox.Attribute("Checked")?.Value == "ShowUnusedItemsCheckBox_Changed" &&
            showUnusedItemsCheckBox.Attribute("Unchecked")?.Value == "ShowUnusedItemsCheckBox_Changed" &&
            showUnusedItemsCheckBox.Attribute("Content")?.Value == "显示当前场景隐藏项（0）" &&
            showUnusedItemsCheckBox.Attribute("ToolTip")?.Value ==
                "只显示当前场景中默认隐藏的物品。" &&
            ReadNamedMainElement("TextBox", "CopiesTextBox").Attribute("TextChanged")?.Value ==
            "CopiesTextBox_TextChanged" &&
            ReadNamedMainElement("TextBox", "CopiesTextBox").Attribute("PreviewMouseLeftButtonDown")?.Value ==
            "SelectAllTextOnFirstClick" &&
            ReadNamedMainElement("TextBox", "CopiesTextBox").Attribute("GotKeyboardFocus")?.Value ==
            "SelectAllTextOnKeyboardFocus",
            "Keep the scene filter and quantity editor wired on the catalog tabs.");
        var battleMapRoot = battleMapXaml.Root ??
            throw new InvalidDataException("BattleMapView.xaml has no root element.");
        var battleMapNamedElements = battleMapXaml
            .Descendants()
            .Select(element => element.Attribute(xamlName)?.Value)
            .Where(value => value is not null)
            .ToHashSet(StringComparer.Ordinal);
        Assert(
            battleMapNamedElements.Contains("MapViewport") &&
            battleMapNamedElements.Contains("MapCanvas") &&
            battleMapNamedElements.Contains("EmptyStatePanel") &&
            battleMapNamedElements.Contains("MapSelectionTextBlock") &&
            battleMapNamedElements.Contains("PrototypeBadgeTextBlock") &&
            battleMapNamedElements.Contains("ForceTownButton") &&
            !battleMapNamedElements.Contains("MapLegend") &&
            battleMapRoot.Attribute("PreviewMouseWheel")?.Value == "BattleMapView_PreviewMouseWheel" &&
            battleMapRoot.Attribute("PreviewMouseRightButtonDown")?.Value ==
                "BattleMapView_PreviewMouseRightButtonDown" &&
            battleMapRoot.Attribute("PreviewMouseRightButtonUp")?.Value ==
                "BattleMapView_PreviewMouseRightButtonUp" &&
            battleMapRoot.Attribute("PreviewMouseMove")?.Value == "BattleMapView_PreviewMouseMove" &&
            battleMapRoot.Attribute("Unloaded") is null &&
            battleMapXamlText.Contains("x:Name=\"PART_Popup\"", StringComparison.Ordinal) &&
            battleMapXamlText.Contains("x:Name=\"ItemsPresenter\"", StringComparison.Ordinal) &&
            battleMapXamlText.Contains("PopupAnimation=\"None\"", StringComparison.Ordinal) &&
            battleMapXamlText.Contains("VerticalOffset=\"-3\"", StringComparison.Ordinal) &&
            !battleMapXamlText.Contains("HorizontalOffset=", StringComparison.Ordinal) &&
            !battleMapXamlText.Contains("PlacementTarget=\"{Binding ElementName=ItemChrome}\"", StringComparison.Ordinal),
            "The battle workspace needs the map, force-town action, pointer handlers and aligned popup menu.");
        var battleEncounterDialogNames = battleEncounterDialog
            .Descendants()
            .Select(element => element.Attribute(xamlName)?.Value)
            .Where(value => value is not null)
            .ToHashSet(StringComparer.Ordinal);
        Assert(
            battleEncounterDialogNames.Contains("SearchTextBox") &&
            battleEncounterDialogNames.Contains("DifficultyComboBox") &&
            battleEncounterDialogNames.Contains("EncounterGrid") &&
            battleEncounterDialogNames.Contains("ConfirmButton") &&
            battleEncounterDialog.Descendants()
                .Any(element => element.Name.LocalName == "TextBlock" &&
                                ((string?)element.Attribute("Text"))?.Contains(
                                    "PreferredComposition",
                                    StringComparison.Ordinal) == true) &&
            !battleEncounterDialog.Descendants()
                .Any(element => (string?)element.Attribute("Header") == "游荡 ID") &&
            !battleEncounterDialog.Descendants()
                .Any(element => element.Name.LocalName == "DataGridTextColumn" &&
                                (string?)element.Attribute("Header") == "难度"),
            "The encounter picker should offer a difficulty filter, search box and composition column.");
        var battleAttachmentDialogNames = battleAttachmentDialog
            .Descendants()
            .Select(element => element.Attribute(xamlName)?.Value)
            .Where(value => value is not null)
            .ToHashSet(StringComparer.Ordinal);
        Assert(
            battleAttachmentDialogNames.Contains("SearchTextBox") &&
            battleAttachmentDialogNames.Contains("AttachmentGrid") &&
            battleAttachmentDialogNames.Contains("ConfirmButton") &&
            battleAttachmentDialog.Descendants()
                .Any(element => (string?)element.Attribute("Header") == "中文名") &&
            battleAttachmentDialog.Descendants()
                .Any(element => (string?)element.Attribute("Header") == "English") &&
            battleAttachmentDialog.Descendants()
                .Any(element => (string?)element.Attribute("Header") == "ID") &&
            battleAttachmentDialog.Descendants()
                .Any(element => (string?)element.Attribute("Header") == "来源"),
            "The attachment picker should offer bilingual names, ID, source and search.");
        Assert(
            mainWindowXaml.Descendants()
                .Any(element => element.Name.LocalName == "BattleMapView" &&
                                element.Attribute(xamlName)?.Value == "BattleMapPanel") &&
            battleMapDesign.Contains("transactional delete and party movement", StringComparison.OrdinalIgnoreCase) &&
            battleMapDesign.Contains("loaded at runtime from the user's selected Darkest Dungeon installation", StringComparison.Ordinal) &&
            battleMapDesign.Contains("Original game artwork is not copied into or redistributed", StringComparison.Ordinal) &&
            battleMapDesign.Contains("boss picker is global", StringComparison.OrdinalIgnoreCase) &&
            battleMapDesign.Contains("does not render, select, right-click, or offer movement", StringComparison.Ordinal) &&
            battleMapDesign.Contains("must not apply a Cartesian Y-axis inversion", StringComparison.Ordinal) &&
            battleMapDesign.Contains("display-only global-vision rule", StringComparison.Ordinal) &&
            battleMapDesign.Contains("does not reveal the map inside the game or write scouting progress", StringComparison.Ordinal) &&
            battleMapDesign.Contains("Both paths preserve persisted knowledge, topology and quest identifiers", StringComparison.Ordinal) &&
            battleMapDesign.Contains("does not read game process memory", StringComparison.OrdinalIgnoreCase) &&
            battleMapDesign.Contains("guarded current-table battle placement", StringComparison.OrdinalIgnoreCase) &&
            battleMapDesign.Contains("Deterministic Encounter Bridge probe", StringComparison.Ordinal) &&
            battleMapDesign.Contains("does not require repeatedly starting expeditions", StringComparison.Ordinal) &&
            battleMapDesign.Contains("direct save-based force-town recovery", StringComparison.OrdinalIgnoreCase) &&
            battleMapDesign.Contains("base_root.inraid", StringComparison.Ordinal) &&
            battleMapDesign.Contains("base_root.raiddungeon", StringComparison.Ordinal) &&
            battleMapDesign.Contains("full-profile backup", StringComparison.OrdinalIgnoreCase),
            "The battle panel and its documented map and save contracts must remain available.");
        var rightSelectionPanel = mainWindowXaml
            .Descendants(presentationNamespace + "ContentControl")
            .Single(control => control.Attribute("Content")?.Value == "选择要修改的内容")
            .Ancestors(presentationNamespace + "Border")
            .First();
        var logPanel = mainWindowXaml
            .Descendants(presentationNamespace + "ContentControl")
            .Single(control => control.Attribute("Content")?.Value == "运行日志")
            .Ancestors(presentationNamespace + "Border")
            .First();
        var previewButtonElement = ReadNamedMainElement("Button", "PreviewButton");
        var applyButtonElement = ReadNamedMainElement("Button", "ApplyButton");
        var actionGrid = previewButtonElement.Parent;
        var catalogAndActionsGrid = actionGrid?.Parent;
        var filterGrid = ReadNamedMainElement("TextBox", "SearchTextBox").Parent;
        var filterColumns = filterGrid?.Element(presentationNamespace + "Grid.ColumnDefinitions")
            ?.Elements(presentationNamespace + "ColumnDefinition")
            .ToArray() ?? [];
        Assert(
            rightSelectionPanel.Attribute("BorderThickness")?.Value == "0" &&
            logPanel.Attribute("BorderThickness")?.Value == "0" &&
            !mainWindowXaml.Descendants(presentationNamespace + "ContentControl")
                .Any(control => control.Attribute("Content")?.Value == "预览与写入") &&
            !mainWindowXaml.Descendants(presentationNamespace + "TextBlock")
                .Any(textBlock => textBlock.Attribute("Text")?.Value == "同步保存到项目 logs 目录") &&
            actionGrid is not null &&
            actionGrid == applyButtonElement.Parent &&
            actionGrid.Attribute("Grid.Row")?.Value == "1" &&
            previewButtonElement.Attribute("Grid.Column")?.Value == "1" &&
            applyButtonElement.Attribute("Grid.Column")?.Value == "2" &&
            catalogAndActionsGrid?.Elements(presentationNamespace + "TabControl")
                .Any(tabControl => tabControl.Attribute(xamlName)?.Value == "CatalogTabs") == true &&
            filterColumns.Length == 5 &&
            filterColumns[1].Attribute("Width")?.Value == "3*" &&
            filterColumns[3].Attribute("Width")?.Value == "2*" &&
            filterColumns[3].Attribute("MinWidth")?.Value == "190" &&
            filterColumns[3].Attribute("MaxWidth")?.Value == "260" &&
            ReadNamedMainElement("TextBox", "CopiesTextBox").Attribute("Width")?.Value == "116",
            "The right workspace must rely on its title bands instead of grey outer separators, place preview/apply at the catalog's lower right, remove the redundant log helper, and reserve more width for the hero level/XP field.");
        Assert(
            applicationResourceKeys.Contains("OpenPanelStyle") &&
            mainWindowXaml.Descendants(presentationNamespace + "Border")
                .Count(border => border.Attribute("Style")?.Value == "{StaticResource OpenPanelStyle}") >= 3 &&
            !mainWindowXaml.Descendants(presentationNamespace + "Border")
                .Any(border => border.Attribute("Style")?.Value == "{StaticResource CardStyle}"),
            "Ordinary main-window regions must use open-sided separators instead of nested closed cards; important controls keep their own button frames.");

        var discoveredGame = new GameInstallation(
            @"C:\Steam",
            @"D:\SteamLibrary",
            @"D:\SteamLibrary\steamapps\common\DarkestDungeon",
            @"D:\SteamLibrary\steamapps\workshop\content\262060");
        Assert(
            discoveredGame.DefaultLocalModDirectory == @"D:\SteamLibrary\steamapps\common\DarkestDungeon\mods" &&
            discoveredGame.WorkshopDirectory == @"D:\SteamLibrary\steamapps\workshop\content\262060",
            "Automatic discovery must derive the default local Mod and Workshop paths from the discovered Steam library installation.");

        var discoveryProfiles = new[]
        {
    new SaveProfile("profile_3", @"C:\contract\profile_3", @"C:\contract\profile_3\persist.estate.json", "user", DateTime.UtcNow),
    new SaveProfile("PROFILE_0", @"C:\contract\profile_0", @"C:\contract\profile_0\persist.estate.json", "user", DateTime.UtcNow.AddDays(-1))
};
        Assert(
            SteamDiscovery.SelectDefaultProfile(discoveryProfiles)?.ProfileId == "PROFILE_0",
            "Automatic save selection must prefer profile_0 even when another profile is newer.");
        Assert(
            SteamDiscovery.SelectDefaultProfile(discoveryProfiles.Take(1).ToArray()) == discoveryProfiles[0] &&
            SteamDiscovery.SelectDefaultProfile([]) is null,
            "Automatic save selection must fall back to the first discovered profile and support an empty result.");
        var initialQuirkDialogXaml = LoadLocalizedContractXaml(Path.Combine(
            repositoryRoot,
            "src",
            "DarkestDungeonSaveEditor.App",
            "InitialQuirkSelectionDialog.xaml"));
        var initialQuirkOpenPanels = initialQuirkDialogXaml
            .Descendants(presentationNamespace + "ContentControl")
            .Where(control => control.Attribute("Content")?.Value == "怪癖目录")
            .Select(control => control.Ancestors(presentationNamespace + "Border").First())
            .ToArray();
        Assert(
            initialQuirkDialogXaml.Root?.Attribute("FontFamily")?.Value == "{local:Font Body}" &&
            initialQuirkDialogXaml.Root?.Attribute("Icon")?.Value == "Assets/save-editor.ico" &&
            initialQuirkDialogXaml.Root?.Attribute("Width")?.Value == "1260" &&
            initialQuirkDialogXaml.Root?.Attribute("MinWidth")?.Value == "900" &&
            initialQuirkDialogXaml.Root?.Attribute("MinHeight")?.Value == "560" &&
            HasGamePanelWindowFrame(initialQuirkDialogXaml) &&
            HasOnlySquareCorners(appXaml, mainWindowXaml, initialQuirkDialogXaml, themedDialogXaml) &&
            mainWindowXaml.Descendants(presentationNamespace + "ContentControl")
                .Count(element => element.Attribute("Style")?.Value.Contains("PanelHeaderStyle", StringComparison.Ordinal) == true) >= 3 &&
            initialQuirkDialogXaml.Descendants(presentationNamespace + "ContentControl")
                .Count(element => element.Attribute("Style")?.Value.Contains("PanelHeaderStyle", StringComparison.Ordinal) == true) >= 1 &&
            initialQuirkDialogXaml.Descendants(presentationNamespace + "Border")
                .Count(border => border.Attribute("Style")?.Value == "{StaticResource OpenPanelStyle}") >= 1 &&
            initialQuirkOpenPanels.Length == 1 &&
            initialQuirkOpenPanels.All(border => border.Attribute("BorderThickness")?.Value == "0") &&
            !initialQuirkDialogXaml.Descendants(presentationNamespace + "Border")
                .Any(border => border.Attribute("Background")?.Value == "#9A211E" &&
                               border.Attribute("Grid.Column")?.Value == "0") &&
            !initialQuirkDialogXaml.Descendants(presentationNamespace + "Border")
                .Any(border => border.Attribute("Style")?.Value == "{StaticResource CardStyle}"),
            "Both editor windows must use the app icon, game-matched body font, supported viewport, square double frame, and title-led panels without duplicate outer separators or red header dividers.");
        Assert(
                initialQuirkDialogXaml.Root?.Element(presentationNamespace + "Grid")?
                    .Element(presentationNamespace + "Border")?
                    .Attribute("Background")?.Value == "#90050505",
            "Keep the quirk dialog texture visible through its outer frame.");
        var themedDialogCancelButton = themedDialogXaml
            .Descendants(presentationNamespace + "Button")
            .Single(element => element.Attribute(xamlName)?.Value == "CancelButton");
        var themedDialogConfirmButton = themedDialogXaml
            .Descendants(presentationNamespace + "Button")
            .Single(element => element.Attribute(xamlName)?.Value == "ConfirmButton");
        var themedDialogParchmentBrush = themedDialogXaml
            .Descendants(presentationNamespace + "ImageBrush")
            .Single(element => element.Attribute(xamlNamespace)?.Value == "DialogParchmentBrush");
        var themedDialogParchmentSurface = themedDialogXaml
            .Descendants(presentationNamespace + "Border")
            .Single(element => element.Attribute(xamlName)?.Value == "ParchmentSurfaceBorder");
        Assert(
            themedDialogXaml.Root?.Attribute("Icon")?.Value == "Assets/save-editor.ico" &&
            themedDialogXaml.Root?.Attribute("ResizeMode")?.Value == "NoResize" &&
            themedDialogXaml.Root?.Attribute("ShowInTaskbar")?.Value == "False" &&
            themedDialogXaml.Root?.Attribute("WindowStartupLocation")?.Value == "CenterOwner" &&
            themedDialogXaml.Root?.Attribute("SizeToContent")?.Value == "Height" &&
            HasGamePanelWindowFrame(themedDialogXaml) &&
            themedDialogParchmentBrush.Attribute("ImageSource")?.Value == "Assets/dialog-parchment.png" &&
            themedDialogXaml.Descendants(presentationNamespace + "ScrollViewer")
                .Any(element => element.Attribute("MaxHeight")?.Value == "390" &&
                                element.Attribute("VerticalScrollBarVisibility")?.Value == "Auto") &&
            themedDialogCancelButton.Attribute("Style")?.Value == "{StaticResource GhostButtonStyle}" &&
            themedDialogConfirmButton.Attribute("Style")?.Value == "{StaticResource PrimaryButtonStyle}" &&
            themedDialogParchmentSurface.Attribute("BorderThickness")?.Value == "0" &&
            !themedDialogXaml.Descendants()
                .Any(element => element.Attribute(xamlName)?.Value is
                    "KeyboardHintTextBlock" or "KindMarkerBorder") &&
            !themedDialogXaml.Descendants(presentationNamespace + "Border")
                .Any(element => element.Attribute("Grid.Row")?.Value == "2") &&
            File.Exists(dialogParchmentPath) &&
            new FileInfo(dialogParchmentPath).Length > 100_000 &&
            appProjectText.Contains("<Resource Include=\"Assets\\dialog-parchment.png\" />", StringComparison.Ordinal),
            "Application messages must use an unboxed parchment surface, no lower-left helper or framed marker/footer, the dark outer frame, bounded scrolling, and existing themed action buttons.");
        var initialQuirkBindings = initialQuirkDialogXaml
            .Descendants(presentationNamespace + "DataGridTextColumn")
            .Select(column => column.Attribute("Binding")?.Value)
            .ToArray();
        Assert(
            initialQuirkBindings.Contains("{Binding Kind}", StringComparer.Ordinal) &&
            initialQuirkBindings.Contains("{Binding WriteStatus}", StringComparer.Ordinal) &&
            initialQuirkDialogXaml.Descendants(presentationNamespace + "DataGridTextColumn")
                .Single(column => column.Attribute("Binding")?.Value == "{Binding Kind}")
                .Attribute("Width")?.Value == "96" &&
            initialQuirkDialogXaml.Descendants(presentationNamespace + "DataGridTextColumn")
                .Single(column => column.Attribute("Header")?.Value == "来源")
                .Attribute("MinWidth")?.Value == "135" &&
            (double?)initialQuirkDialogXaml.Descendants(presentationNamespace + "DataGridTextColumn")
                .Single(column => column.Attribute("Header")?.Value == "限制 / 不可用原因")
                .Attribute("MinWidth") >= 190 &&
            !initialQuirkDialogXaml.ToString().Contains("职业禁用项", StringComparison.Ordinal),
            "Leave room for the quirk kind, source and unavailable reason.");
        var initialQuirkGrid = initialQuirkDialogXaml
            .Descendants(presentationNamespace + "DataGrid")
            .Single(grid => grid.Attribute(xamlName)?.Value == "QuirkGrid");
        var initialQuirkCheckBox = initialQuirkGrid
            .Descendants(presentationNamespace + "CheckBox")
            .Single(checkBox => checkBox.Attribute("Click")?.Value == "QuirkCheckBox_Click");
        Assert(
            initialQuirkCheckBox.Attribute("ToolTip") is null &&
            initialQuirkCheckBox.Attribute("ToolTipService.ShowOnDisabled") is null &&
            initialQuirkCheckBox.Attribute("IsEnabled")?.Value == "{Binding IsSelectable}" &&
            initialQuirkGrid.Descendants(presentationNamespace + "DataGridTextColumn").Any(column =>
                column.Attribute("Header")?.Value == "限制 / 不可用原因" &&
                column.Attribute("Binding")?.Value == "{Binding UnavailableReason}"),
            "Quirk checkboxes must not show hover tooltips; selection guards and the unavailable-reason column must remain intact.");
        Assert(
            initialQuirkGrid.Attribute("IsReadOnly")?.Value == "True" &&
            initialQuirkGrid.Attribute("SelectionUnit")?.Value == "FullRow" &&
            initialQuirkGrid.Attribute("CellStyle") is null &&
            initialQuirkGrid.Attribute("RowStyle") is null &&
            initialQuirkCheckBox.Attribute("IsChecked")?.Value == "{Binding IsSelected, Mode=OneWay}",
            "The quirk selector must not open DataGrid edit transactions.");
        var initialQuirkSearchBox = initialQuirkDialogXaml
            .Descendants(presentationNamespace + "TextBox")
            .Single(textBox => textBox.Attribute(xamlName)?.Value == "SearchTextBox");
        Assert(
            initialQuirkSearchBox.Attribute("ToolTip")?.Value ==
                "按怪癖 ID、中英文名、类别、来源或 HP 规则筛选",
            "Describe the searchable quirk fields in the search box.");

        RunUiLayoutContracts(repositoryRoot);
    }
}
