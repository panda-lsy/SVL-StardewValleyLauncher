using System.Reflection;
using System.Security.Cryptography;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace SVL.Android;

/// <summary>
/// 当前 Android MonoGame 3.8.5.1 没有 PC DesktopGL 3.8.0.1641 的部分扩展字段。
/// 此字段桥只解决游戏程序集对缺失字段的二进制链接，不能代替同名渲染行为。
/// </summary>
public static class SvlPcMonoGameCompatFields
{
    public static float SpriteBatchTextureTuckAmount;
}

internal sealed record SvlPcCompatPatchResult(string AssemblyPath, int RemappedFields, int RemappedMethods);

/// <summary>
/// 仅对用户私人目录下的正版 PC 游戏 DLL 创建 Android 私有缓存补丁副本。
/// 不改写原游戏、不将商业程序集内嵌或导出到 APK，不复制 Cinderbox 补丁实现。
/// </summary>
internal static class SvlPcMonoGameRuntimePatcher
{
    private const string PatchVersion = "v16";

    public static SvlPcCompatPatchResult PatchToPrivateCache(string sourceAssembly, string privateCacheDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceAssembly);
        ArgumentException.ThrowIfNullOrWhiteSpace(privateCacheDirectory);
        if (!File.Exists(sourceAssembly) ||
            (File.GetAttributes(sourceAssembly) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("游戏程序集不存在或是符号链接。");

        // SHA256 防止不同游戏版本碰撞并隔离补丁缓存；不向网络发送摘要或游戏字节。
        var bytes = File.ReadAllBytes(sourceAssembly);
        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var targetDirectory = Path.Combine(privateCacheDirectory, "svl-pc-patches",
            PatchVersion + "-" + hash[..20]);
        var output = Path.Combine(targetDirectory, "Stardew Valley.dll");
        if (File.Exists(output))
            return new(output, -1, -1); // -1 表示命中缓存。

        using var inStream = new MemoryStream(bytes, writable: false);
        using var metadataResolver = new DefaultAssemblyResolver();
        // 仅供 Cecil 解析 PC .NET 6 枚举/常量元数据。
        // 后续 CLR 程序集装载仍禁止从该目录加载 System.* / Microsoft.*。
        metadataResolver.AddSearchDirectory(Path.GetDirectoryName(sourceAssembly)!);
        using var assembly = AssemblyDefinition.ReadAssembly(inStream, new ReaderParameters
        {
            AssemblyResolver = metadataResolver,
            ReadingMode = ReadingMode.Deferred,
            ReadSymbols = false,
            InMemory = true
        });
        if (assembly.Name.HasPublicKey)
            throw new NotSupportedException("该游戏 DLL 使用强名称签名，不能在未重新签名时修改。");

        var module = assembly.MainModule;
        var writer = PcGameCacheSymbols.Prepare(module);
        var field = typeof(SvlPcMonoGameCompatFields).GetField(
            nameof(SvlPcMonoGameCompatFields.SpriteBatchTextureTuckAmount),
            BindingFlags.Public | BindingFlags.Static)
            ?? throw new MissingFieldException("SVL 宿主缺少纹理兼容桥字段。");
        var imported = module.ImportReference(field);
        var addExiting = module.ImportReference(typeof(SvlPcMonoGameCompatHooks)
            .GetMethod(nameof(SvlPcMonoGameCompatHooks.RegisterExiting))!);
        var removeExiting = module.ImportReference(typeof(SvlPcMonoGameCompatHooks)
            .GetMethod(nameof(SvlPcMonoGameCompatHooks.UnregisterExiting))!);
        var addTextInput = module.ImportReference(typeof(SvlPcMonoGameCompatHooks)
            .GetMethod(nameof(SvlPcMonoGameCompatHooks.RegisterTextInput))!);
        var removeTextInput = module.ImportReference(typeof(SvlPcMonoGameCompatHooks)
            .GetMethod(nameof(SvlPcMonoGameCompatHooks.UnregisterTextInput))!);
        var getReverbSettings = module.ImportReference(typeof(SvlPcMonoGameCompatHooks)
            .GetMethod(nameof(SvlPcMonoGameCompatHooks.ReadReverbSettings))!);
        var setReverbSettings = module.ImportReference(typeof(SvlPcMonoGameCompatHooks)
            .GetMethod(nameof(SvlPcMonoGameCompatHooks.WriteReverbSetting))!);
        var addCue = module.ImportReference(typeof(SvlPcSoundBankCompat)
            .GetMethod(nameof(SvlPcSoundBankCompat.AddCue))!);
        var cueExists = module.ImportReference(typeof(SvlPcSoundBankCompat)
            .GetMethod(nameof(SvlPcSoundBankCompat.Exists))!);
        var getCueDefinition = module.ImportReference(typeof(SvlPcSoundBankCompat)
            .GetMethod(nameof(SvlPcSoundBankCompat.GetCueDefinition))!);

        // PC MonoGame CueDefinition 不存在于官方 Android MonoGame，且它是
        // StardewValley.ISoundBank 的公开虚方法参数/返回类型。
        // 必须修改本游戏私有副本内的类型引用，否则 CLR 不能解析整个接口的签名。
        // AudioCategory 在桌面是类，在 Android 是结构体。字段、构造参数和
        // SetVolume 的接收者必须一起指向引用类型桥，不能把结构体当对象传递。
        var cueType = module.ImportReference(typeof(SvlPcCueDefinition));
        var categoryType = module.ImportReference(typeof(SvlPcAudioCategory));
        foreach (var reference in module.GetTypeReferences().Where(x =>
            x.FullName == "Microsoft.Xna.Framework.Audio.AudioCategory" && !x.IsValueType).ToArray())
        {
            reference.Namespace = categoryType.Namespace;
            reference.Name = categoryType.Name;
            reference.Scope = categoryType.Scope;
        }
        var cueTypeRemaps = 0;
        foreach (var reference in module.GetTypeReferences().Where(x =>
            x.FullName == "Microsoft.Xna.Framework.Audio.CueDefinition").ToArray())
        {
            reference.Namespace = cueType.Namespace;
            reference.Name = cueType.Name;
            reference.Scope = cueType.Scope;
            cueTypeRemaps++;
        }
        global::Android.Util.Log.Info("SVL.PcAbi",
            $"游戏内 CueDefinition 接口类型引用重定向 {cueTypeRemaps} 处。");

        // PC LocalizedContentManager 会创建自己的 ContentManager；在 Android 上
        // 原版基类默认读取 APK Assets，必须仅替换这一个直接基类的 OpenStream。
        var localizedManager = module.Types.FirstOrDefault(x =>
            x.FullName == "StardewValley.LocalizedContentManager")
            ?? throw new TypeLoadException("游戏缺少 LocalizedContentManager，无法挂载 PC 内容。");
        if (localizedManager.BaseType?.FullName !=
            "Microsoft.Xna.Framework.Content.ContentManager")
            throw new NotSupportedException("未知的 LocalizedContentManager 基类结构。");
        var externalBaseCtor = module.ImportReference(
            typeof(SvlAndroidExternalContentManager).GetConstructor(
                [typeof(IServiceProvider), typeof(string)])!);
        var contentCtorRemaps = 0;
        foreach (var ctor in localizedManager.Methods.Where(m =>
            m.IsConstructor && !m.IsStatic && m.HasBody))
        {
            foreach (var inst in ctor.Body.Instructions)
            {
                if (inst.Operand is MethodReference baseCtor &&
                    baseCtor.Name == ".ctor" &&
                    baseCtor.DeclaringType.FullName ==
                        "Microsoft.Xna.Framework.Content.ContentManager" &&
                    baseCtor.Parameters.Count == 2)
                {
                    inst.Operand = externalBaseCtor;
                    contentCtorRemaps++;
                }
            }
        }
        if (contentCtorRemaps != 1)
            throw new NotSupportedException("LocalizedContentManager 的直接 base 构造未唯一匹配。");
        localizedManager.BaseType = module.ImportReference(
            typeof(SvlAndroidExternalContentManager));

        // 对实际游戏使用的 PC 扩展进行严格签名的静态桥接，而不是加载 DesktopGL DLL。
        var desktopApiMethods = new Dictionary<string, MethodReference>(StringComparer.Ordinal)
        {
            ["Microsoft.Xna.Framework.GraphicsDeviceManager::set_PreferredBackBufferWidth"] = module.ImportReference(
                typeof(SvlPcGraphicsApiCompat).GetMethod(nameof(SvlPcGraphicsApiCompat.SetSurfaceWidth))!),
            ["Microsoft.Xna.Framework.GraphicsDeviceManager::set_PreferredBackBufferHeight"] = module.ImportReference(
                typeof(SvlPcGraphicsApiCompat).GetMethod(nameof(SvlPcGraphicsApiCompat.SetSurfaceHeight))!),
            ["Microsoft.Xna.Framework.GameWindow::GetDisplayIndex"] = module.ImportReference(
                typeof(SvlPcGraphicsApiCompat).GetMethod(nameof(SvlPcGraphicsApiCompat.GetDisplayIndex))!),
            ["Microsoft.Xna.Framework.GameWindow::GetDisplayBounds"] = module.ImportReference(
                typeof(SvlPcGraphicsApiCompat).GetMethod(nameof(SvlPcGraphicsApiCompat.GetDisplayBounds))!),
            ["Microsoft.Xna.Framework.GameWindow::CenterOnDisplay"] = module.ImportReference(
                typeof(SvlPcGraphicsApiCompat).GetMethod(nameof(SvlPcGraphicsApiCompat.CenterOnDisplay))!),
            ["Microsoft.Xna.Framework.Graphics.Texture2D::get_ActualWidth"] = module.ImportReference(
                typeof(SvlPcGraphicsApiCompat).GetMethod(nameof(SvlPcGraphicsApiCompat.GetActualWidth))!),
            ["Microsoft.Xna.Framework.Graphics.Texture2D::get_ActualHeight"] = module.ImportReference(
                typeof(SvlPcGraphicsApiCompat).GetMethod(nameof(SvlPcGraphicsApiCompat.GetActualHeight))!),
            ["Microsoft.Xna.Framework.Graphics.Texture2D::SetImageSize"] = module.ImportReference(
                typeof(SvlPcGraphicsApiCompat).GetMethod(nameof(SvlPcGraphicsApiCompat.SetImageSize))!),
            ["Microsoft.Xna.Framework.Audio.AudioEngine::GetCategory"] = module.ImportReference(
                typeof(SvlPcAudioApiCompat).GetMethod(nameof(SvlPcAudioApiCompat.GetCategory))!),
            ["Microsoft.Xna.Framework.Audio.AudioEngine::GetCategoryIndex"] = module.ImportReference(
                typeof(SvlPcAudioApiCompat).GetMethod(nameof(SvlPcAudioApiCompat.GetCategoryIndex))!),
            ["Microsoft.Xna.Framework.Audio.Cue::get_Pitch"] = module.ImportReference(
                typeof(SvlPcAudioApiCompat).GetMethod(nameof(SvlPcAudioApiCompat.GetPitch))!),
            ["Microsoft.Xna.Framework.Audio.Cue::set_Pitch"] = module.ImportReference(
                typeof(SvlPcAudioApiCompat).GetMethod(nameof(SvlPcAudioApiCompat.SetPitch))!),
            ["Microsoft.Xna.Framework.Audio.Cue::get_Volume"] = module.ImportReference(
                typeof(SvlPcAudioApiCompat).GetMethod(nameof(SvlPcAudioApiCompat.GetVolume))!),
            ["Microsoft.Xna.Framework.Audio.Cue::set_Volume"] = module.ImportReference(
                typeof(SvlPcAudioApiCompat).GetMethod(nameof(SvlPcAudioApiCompat.SetVolume))!),
            ["Microsoft.Xna.Framework.Audio.Cue::get_IsPitchBeingControlledByRPC"] = module.ImportReference(
                typeof(SvlPcAudioApiCompat).GetMethod(nameof(SvlPcAudioApiCompat.IsPitchBeingControlledByRpc))!),
        };

        var getMouseState = module.ImportReference(typeof(SvlPcAndroidMouseBridge)
            .GetMethod(nameof(SvlPcAndroidMouseBridge.GetState))!);
        var setMousePosition = module.ImportReference(typeof(SvlPcAndroidMouseBridge)
            .GetMethod(nameof(SvlPcAndroidMouseBridge.SetPosition))!);
        var getKeyboardState = module.ImportReference(typeof(SvlPcAndroidKeyboardBridge)
            .GetMethod(nameof(SvlPcAndroidKeyboardBridge.GetState))!);
        var skiaCreateSurface = module.ImportReference(typeof(SvlPcSkiaCompat)
            .GetMethod(nameof(SvlPcSkiaCompat.CreateSurface))!);
        var createOggStreamSoundEffect = module.ImportReference(typeof(SvlPcAudioApiCompat)
            .GetMethod(nameof(SvlPcAudioApiCompat.CreateOggStreamSoundEffect))!);
        var soundEffectFromStream = module.ImportReference(typeof(SvlPcAudioApiCompat)
            .GetMethod(nameof(SvlPcAudioApiCompat.FromStream))!);
        var audioFactories = new[] { nameof(SvlPcXact.Engine), nameof(SvlPcXact.Waves), nameof(SvlPcXact.Sounds) }
            .Select(name => module.ImportReference(typeof(SvlPcXact).GetMethod(name)!))
            .ToDictionary(factory => factory.ReturnType.FullName);

        var replaced = 0;
        var redirectedEvents = contentCtorRemaps;
        foreach (var type in module.Types)
            PatchType(type);

        void PatchType(TypeDefinition type)
        {
            foreach (var method in type.Methods)
            {
                if (!method.HasBody) continue;
                // 一些兼容签名需要追加栈类型转换；使用快照防止遍历期插入 IL 导致枚举失效。
                foreach (var instruction in method.Body.Instructions.ToArray())
                {
                    if (instruction.OpCode == OpCodes.Newobj &&
                        instruction.Operand is MethodReference oggCtor &&
                        oggCtor.DeclaringType.FullName == "Microsoft.Xna.Framework.Audio.OggStreamSoundEffect" &&
                        oggCtor.Name == ".ctor" &&
                        oggCtor.Parameters.Count == 1 &&
                        oggCtor.Parameters[0].ParameterType.MetadataType == MetadataType.String)
                    {
                        instruction.OpCode = OpCodes.Call;
                        instruction.Operand = createOggStreamSoundEffect;
                        redirectedEvents++;
                        continue;
                    }

                    if (instruction.OpCode == OpCodes.Call &&
                        instruction.Operand is MethodReference fromStreamRef &&
                        !fromStreamRef.HasThis &&
                        fromStreamRef.DeclaringType.FullName == "Microsoft.Xna.Framework.Audio.SoundEffect" &&
                        fromStreamRef.Name == "FromStream" &&
                        fromStreamRef.Parameters.Count == 2 &&
                        fromStreamRef.Parameters[0].ParameterType.FullName == "System.IO.Stream" &&
                        fromStreamRef.Parameters[1].ParameterType.MetadataType == MetadataType.Boolean)
                    {
                        instruction.Operand = soundEffectFromStream;
                        redirectedEvents++;
                        continue;
                    }

                    if (instruction.OpCode == OpCodes.Newobj && instruction.Operand is MethodReference ctor &&
                        audioFactories.TryGetValue(ctor.DeclaringType.FullName, out var factory) &&
                        ctor.Parameters.Select(p => p.ParameterType.FullName)
                            .SequenceEqual(factory.Parameters.Select(p => p.ParameterType.FullName)))
                    {
                        instruction.OpCode = OpCodes.Call;
                        instruction.Operand = factory;
                        redirectedEvents++;
                        continue;
                    }

                    if (instruction.Operand is MethodReference skiaSurfaceRef &&
                        skiaSurfaceRef.DeclaringType.FullName == "SkiaSharp.SKSurface" &&
                        skiaSurfaceRef.Name == "Create" &&
                        !skiaSurfaceRef.HasThis &&
                        skiaSurfaceRef.Parameters.Count == 4 &&
                        skiaSurfaceRef.Parameters[0].ParameterType.MetadataType == MetadataType.Int32 &&
                        skiaSurfaceRef.Parameters[1].ParameterType.MetadataType == MetadataType.Int32 &&
                        skiaSurfaceRef.Parameters[2].ParameterType.FullName == "SkiaSharp.SKColorType" &&
                        skiaSurfaceRef.Parameters[3].ParameterType.FullName == "SkiaSharp.SKAlphaType")
                    {
                        if (instruction.OpCode != OpCodes.Call)
                            throw new NotSupportedException("未知的 SkiaSharp.SKSurface.Create IL 指令。");
                        instruction.Operand = skiaCreateSurface;
                        redirectedEvents++;
                        continue;
                    }

                    if (instruction.Operand is MethodReference keyboardRef &&
                        keyboardRef.DeclaringType.FullName == "Microsoft.Xna.Framework.Input.Keyboard" &&
                        keyboardRef.Name == "GetState" &&
                        keyboardRef.Parameters.Count == 0 &&
                        !keyboardRef.HasThis)
                    {
                        if (instruction.OpCode != OpCodes.Call)
                            throw new NotSupportedException("未知的 PC Keyboard.GetState IL 指令。");
                        instruction.Operand = getKeyboardState;
                        redirectedEvents++;
                        continue;
                    }

                    if (instruction.Operand is MethodReference mouseRef &&
                        mouseRef.DeclaringType.FullName == "Microsoft.Xna.Framework.Input.Mouse" &&
                        mouseRef.Name is "GetState" or "SetPosition")
                    {
                        if (instruction.OpCode != OpCodes.Call || mouseRef.HasThis ||
                            (mouseRef.Name == "GetState" && mouseRef.Parameters.Count != 0) ||
                            (mouseRef.Name == "SetPosition" && mouseRef.Parameters.Count != 2))
                            throw new NotSupportedException("未知的 PC Mouse 输入方法：" + mouseRef.FullName);
                        instruction.Operand = mouseRef.Name == "GetState"
                            ? getMouseState : setMousePosition;
                        redirectedEvents++;
                        continue;
                    }

                    if (instruction.Operand is MethodReference desktopApiRef &&
                        desktopApiRef.HasThis &&
                        desktopApiMethods.TryGetValue(
                            desktopApiRef.DeclaringType.FullName + "::" + desktopApiRef.Name,
                            out var desktopBridge))
                    {
                        if (instruction.OpCode != OpCodes.Call &&
                            instruction.OpCode != OpCodes.Callvirt)
                            throw new NotSupportedException(
                                "未知的 MonoGame 桌面成员 IL 指令：" + desktopApiRef.FullName);
                        instruction.OpCode = OpCodes.Call;
                        instruction.Operand = desktopBridge;
                        redirectedEvents++;
                        continue;
                    }

                    if (instruction.Operand is FieldReference reference &&
                        reference.DeclaringType.FullName == "Microsoft.Xna.Framework.Graphics.SpriteBatch" &&
                        reference.Name == "TextureTuckAmount")
                    {
                        if (instruction.OpCode != OpCodes.Ldsfld &&
                            instruction.OpCode != OpCodes.Stsfld &&
                            instruction.OpCode != OpCodes.Ldsflda)
                            throw new NotSupportedException("未知的 SpriteBatch 纹理字段 IL 指令。");
                        instruction.Operand = imported;
                        replaced++;
                        continue;
                    }

                    if (instruction.Operand is MethodReference methodRef &&
                        methodRef.DeclaringType.FullName == "Microsoft.Xna.Framework.Game" &&
                        (methodRef.Name is "add_Exiting" or "remove_Exiting"))
                    {
                        // 原调用入栈：Game 接收者、EventHandler<EventArgs>；
                        // 改为接受同两项参数的静态桥，签名必须保持栈平衡。
                        if (instruction.OpCode != OpCodes.Call && instruction.OpCode != OpCodes.Callvirt)
                            throw new NotSupportedException("未知的 Game.Exiting 事件 IL 指令。");
                        instruction.OpCode = OpCodes.Call;
                        instruction.Operand = methodRef.Name == "add_Exiting"
                            ? addExiting : removeExiting;
                        redirectedEvents++;
                        continue;
                    }

                    if (instruction.Operand is MethodReference textInputRef &&
                        textInputRef.DeclaringType.FullName == "Microsoft.Xna.Framework.GameWindow" &&
                        (textInputRef.Name is "add_TextInput" or "remove_TextInput"))
                    {
                        // 保留 GameWindow 和 EventHandler<TextInputEventArgs> 两个栈参数，
                        // 只将桌面事件访问器重定向到 SVL Android 输入桥。
                        if (instruction.OpCode != OpCodes.Call && instruction.OpCode != OpCodes.Callvirt)
                            throw new NotSupportedException("未知的 GameWindow.TextInput 事件 IL 指令。");
                        instruction.OpCode = OpCodes.Call;
                        instruction.Operand = textInputRef.Name == "add_TextInput"
                            ? addTextInput : removeTextInput;
                        redirectedEvents++;
                        continue;
                    }

                    if (instruction.Operand is MethodReference soundBankRef &&
                        soundBankRef.DeclaringType.FullName == "Microsoft.Xna.Framework.Audio.SoundBank" &&
                        soundBankRef.Name is "AddCue" or "Exists" or "GetCueDefinition")
                    {
                        if ((instruction.OpCode != OpCodes.Call && instruction.OpCode != OpCodes.Callvirt) ||
                            !soundBankRef.HasThis)
                            throw new NotSupportedException("未知的 SoundBank 扩展 API 调用。");
                        instruction.OpCode = OpCodes.Call;
                        instruction.Operand = soundBankRef.Name switch
                        {
                            "AddCue" => addCue,
                            "Exists" => cueExists,
                            "GetCueDefinition" => getCueDefinition,
                            _ => throw new NotSupportedException(soundBankRef.Name)
                        };
                        redirectedEvents++;
                        continue;
                    }

                    if (instruction.Operand is MethodReference audioRef &&
                        audioRef.DeclaringType.FullName == "Microsoft.Xna.Framework.Audio.AudioEngine" &&
                        audioRef.Name == "GetReverbSettings")
                    {
                        // 保持 object 桥接，避免在 PC 调用侧绑定不同版本的混响 ABI。
                        if ((instruction.OpCode != OpCodes.Call && instruction.OpCode != OpCodes.Callvirt) ||
                            !audioRef.HasThis || audioRef.Parameters.Count != 0)
                            throw new NotSupportedException("未知的 GetReverbSettings 调用签名。");
                        instruction.OpCode = OpCodes.Call;
                        instruction.Operand = getReverbSettings;
                        redirectedEvents++;
                        continue;
                    }

                    if (instruction.Operand is MethodReference reverbRef &&
                        reverbRef.DeclaringType.FullName == "Microsoft.Xna.Framework.Audio.ReverbSettings" &&
                        reverbRef.Name == "set_Item")
                    {
                        // 原栈 ReverbSettings,int,float；新方法接收 object,int,float，
                        // 由 SVL 桥接到当前引擎的实际 DSP 参数。
                        if ((instruction.OpCode != OpCodes.Call && instruction.OpCode != OpCodes.Callvirt) ||
                            !reverbRef.HasThis || reverbRef.Parameters.Count != 2 ||
                            reverbRef.Parameters[0].ParameterType.MetadataType != MetadataType.Int32 ||
                            reverbRef.Parameters[1].ParameterType.MetadataType != MetadataType.Single)
                            throw new NotSupportedException("未知的 ReverbSettings.set_Item 调用签名。");
                        instruction.OpCode = OpCodes.Call;
                        instruction.Operand = setReverbSettings;
                        redirectedEvents++;
                    }
                }
            }
            foreach (var nested in type.NestedTypes) PatchType(nested);
        }

        if (replaced == 0)
            throw new InvalidDataException("未找到需要重定向的 SpriteBatch.TextureTuckAmount 引用。");

        Directory.CreateDirectory(targetDirectory);
        var temporary = output + ".tmp";
        try
        {
            assembly.Write(temporary, writer);
            File.Move(temporary, output, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }

        return new(output, replaced, redirectedEvents);
    }
}
