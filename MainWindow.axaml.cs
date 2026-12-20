using System.Buffers.Binary;
using System.Globalization;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace AssEmbly.DebuggerGUI
{
    public enum RunningState
    {
        Stopped,
        Paused,
        Running,
        AwaitingInput
    }

    public enum JumpArrowStyle
    {
        Unconditional,
        UnconditionalWillJump,
        ConditionalSatisfied,
        ConditionalSatisfiedWillJump,
        ConditionalUnsatisfied
    }

    /// <summary>
    /// Interaction logic for MainWindow.xaml
    /// </summary>
    public partial class MainWindow : Window, IDisposable
    {
        public Processor? DebuggingProcessor { get; private set; }

        public ulong SelectedMemoryAddress { get; private set; } = 0;

        private ProgramStateSave programState = new("AssEmbly-DebuggerGUI-Default");

        private string? lastOpenedPath;

        private CancellationTokenSource cancellationTokenSource = new();

        private BackgroundRunner? processorRunner;

        private readonly TextBlock[] registerValueBlocks;
        private readonly TextBlock[] registerValueExtraBlocks;
        private readonly Dictionary<StatusFlags, TextBlock> statusFlagBlocks;

        private readonly StackPanel[] memoryBytePanels;
        private readonly StackPanel[] memoryAsciiPanels;

        private readonly VirtualConsoleOutputStream consoleOutput;
        private readonly VirtualConsoleInputStream consoleInput;

        private readonly DisassemblerOptions disassemblerOptions = new(false, false, true, true, true);

        private Dictionary<ulong, (string Line, List<ulong> References)> disassembledLines = new();
        private List<Range> disassembledAddresses = new();

        private readonly Dictionary<ulong, int> currentlyRenderedInstructions = new();
        private readonly Dictionary<ulong, int> currentMaxArrowIndentation = new();
        private readonly Dictionary<ulong, int> currentlyRenderedPointerArrows = new();

        private readonly Dictionary<ulong, int> currentlyRenderedStackItems = new();

        private readonly FontFamily codeFont = new("Consolas");

        private readonly SyntaxHighlighting highlighter = new();

        private readonly RowDefinition memoryDataRow;

        private const double lineHeight = 14;

        private const double jumpArrowOffset = lineHeight / 2;
        private const double jumpArrowSpacing = 10;
        private const double jumpArrowMinSize = 21;
        private const double jumpArrowHeadSize = 3;

        public MainWindow()
        {
            InitializeComponent();

            registerValueBlocks = new TextBlock[16]
            {
                rpoValue, rsoValue, rsbValue, rsfValue, rrvValue, rfpValue,
                rg0Value, rg1Value, rg2Value, rg3Value, rg4Value, rg5Value,
                rg6Value, rg7Value, rg8Value, rg9Value
            };
            registerValueExtraBlocks = new TextBlock[16]
            {
                rpoValueExtra, rsoValueExtra, rsbValueExtra, rsfValueExtra, rrvValueExtra, rfpValueExtra,
                rg0ValueExtra, rg1ValueExtra, rg2ValueExtra, rg3ValueExtra, rg4ValueExtra, rg5ValueExtra,
                rg6ValueExtra, rg7ValueExtra, rg8ValueExtra, rg9ValueExtra
            };
            statusFlagBlocks = new Dictionary<StatusFlags, TextBlock>()
            {
                { StatusFlags.Zero, zeroFlagText },
                { StatusFlags.Carry, carryFlagText },
                { StatusFlags.FileEnd, fileEndFlagText },
                { StatusFlags.Sign, signFlagText },
                { StatusFlags.Overflow, overflowFlagText },
                { StatusFlags.AutoEcho, autoEchoFlagText }
            };

            memoryBytePanels = new StackPanel[16]
            {
                memoryBytesPanel0, memoryBytesPanel1, memoryBytesPanel2, memoryBytesPanel3,
                memoryBytesPanel4, memoryBytesPanel5, memoryBytesPanel6, memoryBytesPanel7,
                memoryBytesPanel8, memoryBytesPanel9, memoryBytesPanelA, memoryBytesPanelB,
                memoryBytesPanelC, memoryBytesPanelD, memoryBytesPanelE, memoryBytesPanelF
            };
            memoryAsciiPanels = new StackPanel[16]
            {
                memoryAsciiPanel0, memoryAsciiPanel1, memoryAsciiPanel2, memoryAsciiPanel3,
                memoryAsciiPanel4, memoryAsciiPanel5, memoryAsciiPanel6, memoryAsciiPanel7,
                memoryAsciiPanel8, memoryAsciiPanel9, memoryAsciiPanelA, memoryAsciiPanelB,
                memoryAsciiPanelC, memoryAsciiPanelD, memoryAsciiPanelE, memoryAsciiPanelF
            };

            consoleOutput = new VirtualConsoleOutputStream(consoleOutputBlock, Dispatcher);
            consoleInput = new VirtualConsoleInputStream(consoleInputBox, Dispatcher);

            memoryDataRow = memoryDataGrid.RowDefinitions[1];

            // Prevent key down events being captured by built-in Avalonia actions.
            AddHandler(KeyDownEvent, Window_KeyDown, RoutingStrategies.Tunnel);
        }

        ~MainWindow()
        {
            Dispose();
        }

        public async Task LoadExecutable(string path)
        {
            AAPFile executable;
            try
            {
                executable = new AAPFile(await File.ReadAllBytesAsync(path));
            }
            catch (Exception exc)
            {
                await ShowErrorDialog(exc.Message, "Error loading executable");
                return;
            }

            Environment.CurrentDirectory = System.IO.Path.GetDirectoryName(path) ?? Environment.CurrentDirectory;

            await LoadExecutable(System.IO.Path.GetFileName(path), executable.Program, executable.EntryPoint);

            lastOpenedPath = path;
            executablePathText.Text = path;

            DisassembleFromProgramOffset(executable.EntryPoint);

            UpdateAllInformation();
        }

        public async Task LoadRawExecutable(string path)
        {
            byte[] executable;
            try
            {
                executable = await File.ReadAllBytesAsync(path);
            }
            catch (Exception exc)
            {
                await ShowErrorDialog(exc.Message, "Error loading executable");
                return;
            }

            Environment.CurrentDirectory = System.IO.Path.GetDirectoryName(path) ?? Environment.CurrentDirectory;

            await LoadExecutable(System.IO.Path.GetFileName(path), executable, 0);

            lastOpenedPath = path;
            executablePathText.Text = path;
        }

        public async Task LoadExecutable(string programName, byte[] program, ulong entryPoint)
        {
            if (!ulong.TryParse(memorySizeInput.Text, out ulong memorySize))
            {
                await ShowErrorDialog("Entered memory size is not valid.", "Error creating processor");
                return;
            }

            UnloadExecutable();

            try
            {
                DebuggingProcessor = new Processor(memorySize, entryPoint,
                    forceV1.IsChecked ?? false, mapStack.IsChecked ?? true, autoEcho.IsChecked ?? false);
                DebuggingProcessor.LoadProgram(program);
                processorRunner = new BackgroundRunner(DebuggingProcessor, Dispatcher, consoleOutput, consoleInput);
                programState = ProgramStateSave.LoadOrCreateNew(programName, out bool loadedExisting);
                if (!loadedExisting)
                {
                    programState.Labels["ENTRY"] = entryPoint;
                }
                UpdateRunningState(RunningState.Paused);
            }
            catch (Exception exc)
            {
                await ShowErrorDialog(exc.Message, "Error creating processor");
                return;
            }

            consoleOutputBlock.Text = "";
            consoleInputBox.Text = "";

            memoryScroll.Maximum = Math.Ceiling(DebuggingProcessor.Memory.Length / 16d);

            UpdateAllInformation();
            ReloadDisassembly();
            ScrollToProgramOffset(entryPoint);
        }

        public async Task LoadADI(string path)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            try
            {
                DebugInfo.DebugInfoFile infoFile = DebugInfo.ParseDebugInfoFile(File.ReadAllText(path));

                // Convert Dict<ulong, string[]> to Dict<string, ulong>,
                // where the same address can now appear multiple times, mapped against unique names
                foreach ((ulong address, string[] names) in infoFile.AddressLabels)
                {
                    foreach (string name in names)
                    {
                        programState.Labels[name] = address;
                    }
                }

                disassembledLines.Clear();
                disassembledAddresses.Clear();

                foreach ((ulong address, _) in infoFile.AssembledInstructions.OrderBy(kv => kv.Key))
                {
                    DisassembleFromProgramOffset(address);
                }
            }
            catch (Exception exc)
            {
                await ShowErrorDialog(exc.Message, "Error loading debug information file");
                return;
            }

            UpdateAllInformation();
        }

        public async Task ReloadLastExecutable()
        {
            if (lastOpenedPath is not null)
            {
                await LoadExecutable(lastOpenedPath);
            }
        }

        private void ProcessConsecutiveZeroDisassembly(int start, ref int consecutiveZeroes)
        {
            if (consecutiveZeroes == 0)
            {
                return;
            }

            disassembledLines[(ulong)(start - consecutiveZeroes)] = ("HLT", new List<ulong>());
            disassembledAddresses.Add(new Range(start - consecutiveZeroes, start - consecutiveZeroes + 1));
            if (consecutiveZeroes > 1)
            {
                disassembledLines[(ulong)(start - consecutiveZeroes + 1)] =
                    ($"%PAD {consecutiveZeroes - 1}", new List<ulong>());
                disassembledAddresses.Add(new Range(start - consecutiveZeroes + 1, start));
            }
            consecutiveZeroes = 0;
        }

        private void ReloadDisassemblyAfterPosition(int start)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            ReadOnlySpan<byte> memory = DebuggingProcessor.Memory;
            int consecutiveZeroes = 0;
            while (start < DebuggingProcessor.Memory.Length)
            {
                // Consecutive zeroes are collapsed into a single %PAD directive as an optimisation, though one
                // HLT instruction will always be inserted first.
                if (memory[start] == 0)
                {
                    consecutiveZeroes++;
                    start++;
                    continue;
                }
                ProcessConsecutiveZeroDisassembly(start, ref consecutiveZeroes);

                (string line, ulong additionalOffset, List<ulong> references, _) =
                    Disassembler.DisassembleInstruction(memory[start..], disassemblerOptions, false);

                disassembledLines[(ulong)start] = (line, references);
                disassembledAddresses.Add(new Range(start, start + (long)additionalOffset));

                start += (int)additionalOffset;
            }

            ProcessConsecutiveZeroDisassembly(start, ref consecutiveZeroes);

            programScroll.Maximum = disassembledLines.Count;
        }

        public void ReloadDisassembly()
        {
            disassembledLines.Clear();
            disassembledAddresses.Clear();

            ReloadDisassemblyAfterPosition(0);

            UpdateDisassemblyView();
        }

        public void ScrollToProgramOffset(ulong offset)
        {
            int closestIndex = 0;
            int bestDistance = int.MaxValue;
            for (int i = 0; i < disassembledAddresses.Count; i++)
            {
                int distance = (int)Math.Abs(disassembledAddresses[i].Start - (long)offset);
                if (distance < bestDistance)
                {
                    closestIndex = i;
                    bestDistance = distance;
                }
                else if (distance > bestDistance)
                {
                    // We're getting further away and disassembledAddresses is always in order, so we can stop here.
                    break;
                }
            }
            if (closestIndex < programScroll.Value || closestIndex >= programScroll.Value + programScroll.ViewportSize - 1)
            {
                // Desired item is out of view - scroll it to center (the ScrollBar will clamp the value for us)
                programScroll.Value = closestIndex - (programScroll.ViewportSize / 2);
            }
            UpdateDisassemblyView();
        }

        public void ScrollAndSelectMemoryOffset(ulong offset)
        {
            int closestIndex = (int)offset / 16;
            if (closestIndex < memoryScroll.Value || closestIndex >= memoryScroll.Value + memoryScroll.ViewportSize - 1)
            {
                // Desired item is out of view - scroll it to center (the ScrollBar will clamp the value for us)
                memoryScroll.Value = closestIndex - (memoryScroll.ViewportSize / 2);
            }

            SelectedMemoryAddress = offset;

            UpdateMemoryView();
        }

        public void DisassembleFromProgramOffset(ulong offset, bool force = false)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            if (!force && disassembledLines.ContainsKey(offset))
            {
                // The given offset was already considered to be the start of an instruction,
                // no further disassembly is required.
                return;
            }

            // Remove any conflicting disassembled lines
            disassembledAddresses = disassembledAddresses.Where(a => a.End <= (long)offset).ToList();
            if (disassembledAddresses.Count > 0)
            {
                ulong maxStartAddress = (ulong)disassembledAddresses.Select(a => a.Start).Max();
                disassembledLines = disassembledLines.Where(kv => kv.Key <= maxStartAddress).ToDictionary(kv => kv.Key, kv => kv.Value);
            }
            else
            {
                disassembledLines = new Dictionary<ulong, (string Line, List<ulong> References)>();
            }

            // Fill space between offset and last valid instruction with %DAT
            for (long i = disassembledAddresses.Select(a => a.End).ToList().MaxOrDefault(0); i < (long)offset; i++)
            {
                disassembledAddresses.Add(new Range(i, i + 1));
                disassembledLines[(ulong)i] = ($"%DAT 0x{DebuggingProcessor.Memory[i]:X2}", new List<ulong>());
            }

            // Re-disassemble everything after the given offset
            ReloadDisassemblyAfterPosition((int)offset);
        }

        public void DisassembleFromCurrentOffset()
        {
            if (DebuggingProcessor is null || (processorRunner?.IsBusy ?? true))
            {
                return;
            }

            DisassembleFromProgramOffset(DebuggingProcessor.Registers[(int)Register.rpo], true);
            UpdateDisassemblyView();
        }

        public void BreakExecution()
        {
            cancellationTokenSource.Cancel();
            cancellationTokenSource = new CancellationTokenSource();
        }

        public void ResumeExecution()
        {
            if (processorRunner is null)
            {
                return;
            }
            if (processorRunner.ExecuteUntilBreak(OnBreak, OnException, OnInstructionExecution, programState.Breakpoints, cancellationTokenSource.Token))
            {
                UpdateRunningState(RunningState.Running);
            }
        }

        public void StepIn()
        {
            if (processorRunner is null)
            {
                return;
            }
            if (processorRunner.ExecuteSingleInstruction(OnBreak, OnException, OnInstructionExecution, cancellationTokenSource.Token))
            {
                UpdateRunningState(RunningState.Running);
            }
        }

        public void StepOver()
        {
            if (processorRunner is null)
            {
                return;
            }
            if (processorRunner.ExecuteOverFunction(OnBreak, OnException, OnInstructionExecution, cancellationTokenSource.Token))
            {
                UpdateRunningState(RunningState.Running);
            }
        }

        public void StepOut()
        {
            if (processorRunner is null)
            {
                return;
            }
            if (processorRunner.ExecuteUntilReturn(OnBreak, OnException, OnInstructionExecution, cancellationTokenSource.Token))
            {
                UpdateRunningState(RunningState.Running);
            }
        }

        public void UnloadExecutable(bool save = true)
        {
            DebuggingProcessor = null;
            processorRunner = null;

            BreakExecution();

            if (save)
            {
                programState.Save();
            }
            programState = new("AssEmbly-DebuggerGUI-Default");

            SelectedMemoryAddress = 0;

            UpdateRunningState(RunningState.Stopped);
            executablePathText.Text = "No executable loaded";
        }

        public async Task DeleteProgramSaveState()
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            programState.Delete();
            UnloadExecutable(false);
            await ReloadLastExecutable();
        }

        public void UpdateAllInformation()
        {
            UpdateRegistersView();
            UpdateDisassemblyView();
            UpdateBreakpointListView();
            UpdateLabelListView();
            UpdateSavedAddressListView();
            UpdateMemoryRegionListView();
            UpdateMemoryView();
            UpdateHeapStatsView();
            UpdateRegisterWatchListView();
            UpdateMemoryWatchListView();
            UpdateCallStackView();
            UpdateStackView();
            UpdateMemoryEditListView();
            UpdateRegisterEditListView();
        }

        public void UpdateRegistersView()
        {
            if (DebuggingProcessor is null)
            {
                return;
            }
            foreach (Register register in Enum.GetValues<Register>())
            {
                TextBlock block = registerValueBlocks[(int)register];
                TextBlock blockExtra = registerValueExtraBlocks[(int)register];

                ulong value = DebuggingProcessor.Registers[(int)register];
                string oldText = block.Text ?? "";
                string newText = value.ToString("X16");
                block.Text = newText;

                // Find most fitting alternate format for value
                double floatingValue = BitConverter.UInt64BitsToDouble(value);
                if (Math.Abs(floatingValue) is >= 0.0000000000000001 and <= ulong.MaxValue)
                {
                    blockExtra.Text = floatingValue.ToString(CultureInfo.InvariantCulture);
                }
                else if ((value & Processor.SignBit) != 0)
                {
                    blockExtra.Text = ((long)value).ToString();
                }
                // >= ' ' and <= '~'
                else if (value is >= 32 and <= 126)
                {
                    blockExtra.Text = $"'{((char)value).EscapeCharacter()}'";
                }
                else
                {
                    blockExtra.Text = value.ToString();
                }

                IBrush textColour = programState.PersistentRegisterEdits.ContainsKey(register)
                    ? Brushes.Gold
                    : oldText != newText
                        ? Brushes.LightCoral
                        : Brushes.White;
                block.Foreground = textColour;
                blockExtra.Foreground = textColour;

                string tooltip = $"{value} = {(long)value} = 0x{value:X} = 0b{value:B} = {floatingValue}";
                if (value is >= 32 and <= 126)
                {
                    tooltip += $" = '{((char)value).EscapeCharacter()}'";
                }
                ToolTip.SetTip(block, tooltip);
            }

            foreach (StatusFlags flag in Enum.GetValues<StatusFlags>())
            {
                if (!statusFlagBlocks.TryGetValue(flag, out TextBlock? block))
                {
                    continue;
                }

                char bit = (DebuggingProcessor.Registers[(int)Register.rsf] & (ulong)flag) != 0 ? '1' : '0';
                string oldText = block.Text ?? "";
                string newText = $"{flag}: {bit}";
                block.Text = newText;

                IBrush textColour = oldText == newText ? Brushes.White : Brushes.LightCoral;
                block.Foreground = textColour;
            }
        }

        public void UpdateDisassemblyView()
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            currentlyRenderedInstructions.Clear();
            programJumpArrowCanvas.Children.Clear();

            int startAddressIndex = (int)programScroll.Value;
            for (int i = 0; i < programCodePanel.Children.Count; i++)
            {
                if (startAddressIndex + i >= disassembledAddresses.Count)
                {
                    programBytesPanel.Children[i].IsVisible = false;
                    programBreakpointsPanel.Children[i].IsVisible = false;
                    programLinesPanel.Children[i].IsVisible = false;
                    programLabelsPanel.Children[i].IsVisible = false;
                    programCodePanel.Children[i].IsVisible = false;
                }
                else
                {
                    Range addressRange = disassembledAddresses[startAddressIndex + i];

                    currentlyRenderedInstructions[(ulong)addressRange.Start] = i;

                    TextBlock bytesBlock = (TextBlock)programBytesPanel.Children[i];
                    bytesBlock.IsVisible = true;
                    bytesBlock.Text = "";
                    if (addressRange.Length < 30)
                    {
                        foreach (byte programByte in
                            DebuggingProcessor!.Memory.AsSpan((int)addressRange.Start, (int)addressRange.Length))
                        {
                            bytesBlock.Text += $"{programByte:X2} ";
                        }
                    }
                    else
                    {
                        // This should only ever be consecutive zeroes collapsed into a %PAD - max instruction size in
                        // AssEmbly is currently 23 bytes.
                        bytesBlock.Text = "...";
                    }
                    ((ContextMenus.ProgramContextMenu)bytesBlock.ContextMenu!).Address = (ulong)addressRange.Start;

                    BreakpointButton breakpointButton = (BreakpointButton)programBreakpointsPanel.Children[i];
                    breakpointButton.IsVisible = true;
                    breakpointButton.Address = (ulong)addressRange.Start;
                    breakpointButton.IsChecked = programState.Breakpoints.Contains(new RegisterValueBreakpoint(Register.rpo, (ulong)addressRange.Start));
                    ((ContextMenus.ProgramContextMenu)breakpointButton.ContextMenu!).Address = (ulong)addressRange.Start;

                    TextBlock lineBlock = (TextBlock)programLinesPanel.Children[i];
                    lineBlock.IsVisible = true;
                    lineBlock.Text = addressRange.Start.ToString("X16");
                    lineBlock.Foreground = (ulong)addressRange.Start == DebuggingProcessor.Registers[(int)Register.rpo]
                        ? Brushes.LightCoral
                        : Brushes.White;
                    ((ContextMenus.ProgramContextMenu)lineBlock.ContextMenu!).Address = (ulong)addressRange.Start;

                    TextBlock labelsBlock = (TextBlock)programLabelsPanel.Children[i];
                    labelsBlock.IsVisible = true;
                    labelsBlock.Text = "";
                    foreach ((string name, _) in programState.Labels.Where(l => l.Value == (ulong)addressRange.Start))
                    {
                        labelsBlock.Text += $":{name} ";
                    }
                    ((ContextMenus.ProgramContextMenu)labelsBlock.ContextMenu!).Address = (ulong)addressRange.Start;

                    TextBlock codeBlock = (TextBlock)programCodePanel.Children[i];
                    codeBlock.IsVisible = true;
                    codeBlock.Inlines = new InlineCollection();
                    ((ContextMenus.ProgramContextMenu)codeBlock.ContextMenu!).Address = (ulong)addressRange.Start;

                    string line = disassembledLines[(ulong)addressRange.Start].Line;
                    foreach (ulong referencedAddress in disassembledLines[(ulong)addressRange.Start].References)
                    {
                        foreach (string label in programState.Labels.Where(kv => kv.Value == referencedAddress).Select(kv => kv.Key))
                        {
                            line += $"  ; 0x{referencedAddress:X} -> :{label}";
                        }
                    }
                    codeBlock.Inlines.AddRange(highlighter.HighlightLine(line));
                }
            }

            UpdateJumpArrows();
        }

        private void UpdateJumpArrows()
        {
            if (DebuggingProcessor is null || disassembledAddresses.Count == 0)
            {
                return;
            }

            currentMaxArrowIndentation.Clear();

            int startAddressIndex = (int)programScroll.Value;

            if (startAddressIndex >= disassembledAddresses.Count || programCodePanel.Children.Count == 0)
            {
                return;
            }

            ulong minDisplayedAddress = (ulong)disassembledAddresses[startAddressIndex].Start;
            ulong maxDisplayedAddress = (ulong)disassembledAddresses[
                Math.Min(startAddressIndex + programCodePanel.Children.Count - 1, disassembledAddresses.Count - 1)].LastIndex;

            for (int i = 0; i < programCodePanel.Children.Count && startAddressIndex + i < disassembledAddresses.Count; i++)
            {
                Range addressRange = disassembledAddresses[startAddressIndex + i];

                bool currentInstruction = (ulong)addressRange.Start == DebuggingProcessor.Registers[(int)Register.rpo];

                ulong offset = (ulong)addressRange.Start;
                // Don't parse an opcode if there isn't enough memory remaining for it
                if (DebuggingProcessor.Memory[offset] != Opcode.FullyQualifiedMarker
                    || offset <= (ulong)DebuggingProcessor.Memory.Length - 3)
                {
                    Opcode instructionOpcode = Opcode.ParseBytes(DebuggingProcessor.Memory, ref offset);
                    offset++;
                    // Don't parse the operand if there isn't enough memory remaining for it
                    if (offset <= (ulong)DebuggingProcessor.Memory.Length - 8)
                    {
                        ulong targetAddress = BinaryPrimitives.ReadUInt64LittleEndian(DebuggingProcessor.Memory.AsSpan((int)offset));
                        bool arrowDrawn = false;
                        int jumpArrowIndex = 0;
                        if (JumpInstructions.UnconditionalJumps.Contains(instructionOpcode))
                        {
                            jumpArrowIndex = currentMaxArrowIndentation
                                .Where(kv => (ulong)addressRange.Start < targetAddress
                                        ? kv.Key >= (ulong)addressRange.Start && kv.Key <= targetAddress
                                        : kv.Key <= (ulong)addressRange.Start && kv.Key >= targetAddress)
                                .Select(kv => kv.Value).DefaultIfEmpty(0).Max();
                            DrawJumpArrow((ulong)addressRange.Start, targetAddress,
                                currentInstruction ? JumpArrowStyle.UnconditionalWillJump : JumpArrowStyle.Unconditional, jumpArrowIndex);
                            arrowDrawn = true;
                        }
                        else if (JumpInstructions.ConditionalJumps.TryGetValue(instructionOpcode,
                            out (StatusFlags Flags, StatusFlags FlagMask)[]? conditions))
                        {
                            jumpArrowIndex = currentMaxArrowIndentation
                                .Where(kv => (ulong)addressRange.Start < targetAddress
                                    ? kv.Key >= (ulong)addressRange.Start && kv.Key <= targetAddress
                                    : kv.Key <= (ulong)addressRange.Start && kv.Key >= targetAddress)
                                .Select(kv => kv.Value).DefaultIfEmpty(0).Max();
                            bool conditionMet = conditions.Any(c =>
                                ((StatusFlags)DebuggingProcessor.Registers[(int)Register.rsf] & c.FlagMask) == c.Flags);
                            DrawJumpArrow((ulong)addressRange.Start, targetAddress,
                                conditionMet
                                    ? currentInstruction
                                        ? JumpArrowStyle.ConditionalSatisfiedWillJump
                                        : JumpArrowStyle.ConditionalSatisfied
                                    : JumpArrowStyle.ConditionalUnsatisfied,
                                jumpArrowIndex);
                            arrowDrawn = true;
                        }

                        if (arrowDrawn)
                        {
                            jumpArrowIndex++;
                            for (ulong address = Math.Min((ulong)addressRange.Start, targetAddress);
                                address <= Math.Max((ulong)addressRange.Start, targetAddress); address++)
                            {
                                if (address > maxDisplayedAddress || address < minDisplayedAddress)
                                {
                                    break;
                                }
                                currentMaxArrowIndentation[address] = jumpArrowIndex;
                            }
                        }
                    }
                }
            }

            currentlyRenderedPointerArrows.Clear();

            for (int i = 0; i < DebuggingProcessor.Registers.Length; i++)
            {
                ulong value = DebuggingProcessor.Registers[i];
                if (currentlyRenderedInstructions.ContainsKey(value))
                {
                    DrawPointerArrow((Register)i, value, currentMaxArrowIndentation.GetValueOrDefault(value));
                }
            }
        }

        public void UpdateBreakpointListView()
        {
            breakpointListAddresses.Children.Clear();
            breakpointListSourceLines.Children.Clear();
            foreach (RegisterValueBreakpoint breakpoint in programState.Breakpoints.OfType<RegisterValueBreakpoint>().OrderBy(b => b.TargetValue))
            {
                ContextMenus.BreakpointListContextMenu contextMenu = new(breakpoint);
                contextMenu.BreakpointRemoved += ContextMenu_BreakpointRemoved;
                contextMenu.BreakpointAdded += ContextMenu_BreakpointAdded;
                contextMenu.ProgramScrolled += ContextMenu_ProgramScrolled;
                contextMenu.MemoryScrolled += ContextMenu_MemoryScrolled;

                breakpointListAddresses.Children.Add(new TextBlock()
                {
                    Text = breakpoint.TargetValue.ToString("X16"),
                    Foreground = breakpoint.TargetValue == DebuggingProcessor!.Registers[(int)Register.rpo]
                        ? Brushes.LightCoral
                        : Brushes.White,
                    FontFamily = codeFont,
                    Margin = new Thickness(5, 1, 5, 0),
                    ContextMenu = contextMenu
                });
                breakpointListSourceLines.Children.Add(new TextBlock()
                {
                    Text = disassembledLines.GetValueOrDefault(breakpoint.TargetValue).Line,
                    Foreground = Brushes.White,
                    FontFamily = codeFont,
                    Margin = new Thickness(5, 1, 5, 0),
                    ContextMenu = contextMenu
                });
            }
        }

        public void UpdateRegisterWatchListView()
        {
            registerWatchListRegisters.Children.Clear();
            registerWatchListTypes.Children.Clear();
            registerWatchListValues.Children.Clear();
            foreach (IRegisterBreakpoint breakpoint in programState.Breakpoints.OfType<IRegisterBreakpoint>().OrderBy(b => b.CheckRegister))
            {
                ContextMenus.WatchContextMenu contextMenu = new(breakpoint);
                contextMenu.WatchRemoved += ContextMenu_WatchRemoved;

                registerWatchListRegisters.Children.Add(new TextBlock()
                {
                    Text = breakpoint.CheckRegister.ToString(),
                    Foreground = Brushes.White,
                    FontFamily = codeFont,
                    Margin = new Thickness(5, 1, 5, 0),
                    ContextMenu = contextMenu
                });
                registerWatchListTypes.Children.Add(new TextBlock()
                {
                    Text = breakpoint is RegisterValueBreakpoint
                        ? "Equal to Value"
                        : "Value Changes",
                    Foreground = Brushes.White,
                    FontFamily = codeFont,
                    Margin = new Thickness(5, 1, 5, 0),
                    ContextMenu = contextMenu
                });
                registerWatchListValues.Children.Add(new TextBlock()
                {
                    Text = breakpoint is RegisterValueBreakpoint valueBreakpoint
                        ? valueBreakpoint.TargetValue.ToString("X16")
                        : "-",
                    Foreground = Brushes.White,
                    FontFamily = codeFont,
                    Margin = new Thickness(5, 1, 5, 0),
                    ContextMenu = contextMenu
                });
            }
        }

        public void UpdateRegisterEditListView()
        {
            registerEditListRegisters.Children.Clear();
            registerEditListValues.Children.Clear();
            foreach ((Register register, ulong value) in programState.PersistentRegisterEdits)
            {
                ContextMenus.RegisterPersistentEditContextMenu contextMenu = new(register);
                contextMenu.EditRemoved += RegisterContextMenu_EditRemoved;

                registerEditListRegisters.Children.Add(new TextBlock()
                {
                    Text = register.ToString(),
                    Foreground = Brushes.White,
                    FontFamily = codeFont,
                    Margin = new Thickness(5, 1, 5, 0),
                    ContextMenu = contextMenu
                });
                registerEditListValues.Children.Add(new TextBlock()
                {
                    Text = value.ToString("X16"),
                    Foreground = Brushes.White,
                    FontFamily = codeFont,
                    Margin = new Thickness(5, 1, 5, 0),
                    ContextMenu = contextMenu
                });
            }
        }

        public void UpdateMemoryWatchListView()
        {
            memoryWatchListAddresses.Children.Clear();
            memoryWatchListSizes.Children.Clear();
            memoryWatchListTypes.Children.Clear();
            memoryWatchListValues.Children.Clear();
            foreach (IMemoryBreakpoint breakpoint in programState.Breakpoints.OfType<IMemoryBreakpoint>().OrderBy(b => b.CheckAddress))
            {
                ContextMenus.WatchContextMenu contextMenu = new(breakpoint);
                contextMenu.WatchRemoved += ContextMenu_WatchRemoved;

                memoryWatchListAddresses.Children.Add(new TextBlock()
                {
                    Text = breakpoint.CheckAddress.ToString("X16"),
                    Foreground = Brushes.White,
                    FontFamily = codeFont,
                    Margin = new Thickness(5, 1, 5, 0),
                    ContextMenu = contextMenu
                });
                memoryWatchListSizes.Children.Add(new TextBlock()
                {
                    Text = breakpoint.CheckSize.ToString(),
                    Foreground = Brushes.White,
                    FontFamily = codeFont,
                    Margin = new Thickness(5, 1, 5, 0),
                    ContextMenu = contextMenu
                });
                memoryWatchListTypes.Children.Add(new TextBlock()
                {
                    Text = breakpoint is MemoryValueBreakpoint
                        ? "Equal to Value"
                        : "Value Changes",
                    Foreground = Brushes.White,
                    FontFamily = codeFont,
                    Margin = new Thickness(5, 1, 5, 0),
                    ContextMenu = contextMenu
                });
                memoryWatchListValues.Children.Add(new TextBlock()
                {
                    Text = breakpoint is MemoryValueBreakpoint valueBreakpoint
                        ? valueBreakpoint.TargetValue.ToString("X16")
                        : "-",
                    Foreground = Brushes.White,
                    FontFamily = codeFont,
                    Margin = new Thickness(5, 1, 5, 0),
                    ContextMenu = contextMenu
                });
            }
        }

        public void UpdateMemoryEditListView()
        {
            memoryEditListAddresses.Children.Clear();
            memoryEditListValues.Children.Clear();
            foreach ((ulong address, byte value) in programState.PersistentMemoryEdits)
            {
                ContextMenus.MemoryPersistentEditContextMenu contextMenu = new(address);
                contextMenu.EditRemoved += ContextMenu_EditRemoved;

                memoryEditListAddresses.Children.Add(new TextBlock()
                {
                    Text = address.ToString("X16"),
                    Foreground = Brushes.White,
                    FontFamily = codeFont,
                    Margin = new Thickness(5, 1, 5, 0),
                    ContextMenu = contextMenu
                });
                memoryEditListValues.Children.Add(new TextBlock()
                {
                    Text = value.ToString("X2"),
                    Foreground = Brushes.White,
                    FontFamily = codeFont,
                    Margin = new Thickness(5, 1, 5, 0),
                    ContextMenu = contextMenu
                });
            }
        }

        public void UpdateLabelListView()
        {
            labelsListNames.Children.Clear();
            labelsListAddresses.Children.Clear();
            foreach ((string name, ulong address) in programState.Labels.OrderBy(l => l.Value))
            {
                ContextMenus.LabelListContextMenu contextMenu = new(name, address);
                contextMenu.LabelRemoved += ContextMenu_LabelRemoved;
                contextMenu.LabelAdded += ContextMenu_LabelAdded;
                contextMenu.LabelDisassembling += ContextMenu_LabelDisassembling;
                contextMenu.ProgramScrolled += ContextMenu_ProgramScrolled;
                contextMenu.MemoryScrolled += ContextMenu_MemoryScrolled;

                labelsListNames.Children.Add(new TextBlock()
                {
                    Text = name,
                    Foreground = Brushes.White,
                    FontFamily = codeFont,
                    Margin = new Thickness(5, 1, 5, 0),
                    ContextMenu = contextMenu
                });
                labelsListAddresses.Children.Add(new TextBlock()
                {
                    Text = address.ToString("X16"),
                    Foreground = address == DebuggingProcessor!.Registers[(int)Register.rpo]
                        ? Brushes.LightCoral
                        : Brushes.White,
                    FontFamily = codeFont,
                    Margin = new Thickness(5, 1, 5, 0),
                    ContextMenu = contextMenu
                });
            }
        }

        public void UpdateSavedAddressListView()
        {
            savedAddressListAddresses.Children.Clear();
            savedAddressListDescriptions.Children.Clear();
            foreach ((ulong address, string description) in programState.SavedAddresses.OrderBy(l => l.Key))
            {
                ContextMenus.SavedAddressListContextMenu contextMenu = new(address);
                contextMenu.AddressRemoved += ContextMenu_AddressRemoved;
                contextMenu.AddressAdded += ContextMenu_AddressAdded;
                contextMenu.ProgramScrolled += ContextMenu_ProgramScrolled;
                contextMenu.MemoryScrolled += ContextMenu_MemoryScrolled;

                savedAddressListAddresses.Children.Add(new TextBlock()
                {
                    Text = address.ToString("X16"),
                    Foreground = address == DebuggingProcessor!.Registers[(int)Register.rpo]
                        ? Brushes.LightCoral
                        : Brushes.White,
                    FontFamily = codeFont,
                    Margin = new Thickness(5, 1, 5, 0),
                    ContextMenu = contextMenu
                });
                savedAddressListDescriptions.Children.Add(new TextBlock()
                {
                    Text = description,
                    Foreground = Brushes.White,
                    FontFamily = codeFont,
                    Margin = new Thickness(5, 1, 5, 0),
                    ContextMenu = contextMenu
                });
            }
        }

        public void UpdateMemoryRegionListView()
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            regionListStartAddresses.Children.Clear();
            regionListEndAddresses.Children.Clear();
            regionListLengths.Children.Clear();
            regionListTypes.Children.Clear();
            foreach (Range region in DebuggingProcessor.MappedMemoryRanges)
            {
                ContextMenus.RegionListContextMenu contextMenu = new((ulong)region.Start);
                contextMenu.LabelAdded += ContextMenu_LabelAddedWithAddress;
                contextMenu.AddressSaved += ContextMenu_AddressSaved;
                contextMenu.ProgramScrolled += ContextMenu_ProgramScrolled;
                contextMenu.MemoryScrolled += ContextMenu_MemoryScrolled;

                regionListStartAddresses.Children.Add(new TextBlock()
                {
                    Text = region.Start.ToString("X16"),
                    Foreground = Brushes.White,
                    FontFamily = codeFont,
                    Margin = new Thickness(5, 1, 5, 0),
                    ContextMenu = contextMenu
                });
                regionListEndAddresses.Children.Add(new TextBlock()
                {
                    Text = region.LastIndex.ToString("X16"),
                    Foreground = Brushes.White,
                    FontFamily = codeFont,
                    Margin = new Thickness(5, 1, 5, 0),
                    ContextMenu = contextMenu
                });
                regionListLengths.Children.Add(new TextBlock()
                {
                    Text = region.Length.ToString("X16"),
                    Foreground = Brushes.White,
                    FontFamily = codeFont,
                    Margin = new Thickness(5, 1, 5, 0),
                    ContextMenu = contextMenu
                });
                regionListTypes.Children.Add(new TextBlock()
                {
                    Text = region.Start == 0
                        ? "Program"
                        : region.End == DebuggingProcessor.Memory.Length
                            ? "Stack"
                            : "Heap",
                    Foreground = Brushes.White,
                    FontFamily = codeFont,
                    Margin = new Thickness(5, 1, 5, 0),
                    ContextMenu = contextMenu
                });
            }
        }

        public void UpdateMemoryView()
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            HashSet<ulong> watchedAddresses = new();
            foreach (IMemoryBreakpoint breakpoint in programState.Breakpoints.OfType<IMemoryBreakpoint>())
            {
                ulong byteCount = breakpoint.CheckSize switch
                {
                    PointerReadSize.Byte => 1,
                    PointerReadSize.Word => 2,
                    PointerReadSize.DoubleWord => 4,
                    PointerReadSize.QuadWord => 8,
                    _ => 1
                };
                for (ulong i = 0; i < byteCount; i++)
                {
                    watchedAddresses.Add(breakpoint.CheckAddress + i);
                }
            }

            int startAddressIndex = (int)memoryScroll.Value;
            for (int i = 0; i < memoryAddressPanel.Children.Count; i++)
            {
                int startAddress = (startAddressIndex + i) * 16;

                TextBlock addressBlock = (TextBlock)memoryAddressPanel.Children[i];
                if (startAddress >= DebuggingProcessor.Memory.Length)
                {
                    addressBlock.IsVisible = false;
                }
                else
                {
                    addressBlock.IsVisible = true;
                    addressBlock.Text = startAddress.ToString("X16");
                }

                for (int addressOffset = 0; addressOffset < 16; addressOffset++)
                {
                    TextBlock dataBlock = (TextBlock)memoryBytePanels[addressOffset].Children[i];
                    TextBlock asciiBlock = (TextBlock)memoryAsciiPanels[addressOffset].Children[i];
                    int address = startAddress + addressOffset;
                    if (address >= DebuggingProcessor.Memory.Length)
                    {
                        dataBlock.IsVisible = false;
                        asciiBlock.IsVisible = false;
                    }
                    else
                    {
                        byte data = DebuggingProcessor.Memory[address];
                        IBrush? background = (ulong)address == SelectedMemoryAddress ? Brushes.Gray : null;

                        ulong? oldAddress = (ulong?)dataBlock.Tag;
                        bool sameAddress = oldAddress is not null && oldAddress == (ulong)address;

                        string tooltip = $"Int8: {(sbyte)data}\nUInt8: {data}";
                        if (address <= DebuggingProcessor.Memory.Length - 2)
                        {
                            ushort word = DebuggingProcessor.ReadMemoryWord((ulong)address);
                            tooltip += $"\n\nInt16: {(short)word}\nUInt16: {word}";
                        }
                        if (address <= DebuggingProcessor.Memory.Length - 4)
                        {
                            uint doubleWord = DebuggingProcessor.ReadMemoryDWord((ulong)address);
                            tooltip += $"\n\nInt32: {(int)doubleWord}\nUInt32: {doubleWord}";
                        }
                        if (address <= DebuggingProcessor.Memory.Length - 8)
                        {
                            ulong quadWord = DebuggingProcessor.ReadMemoryQWord((ulong)address);
                            tooltip += $"\n\nInt64: {(long)quadWord}\nUInt64: {quadWord}" +
                                $"\n\nFloat64: {BitConverter.UInt64BitsToDouble(quadWord)}";
                        }
                        bool anyRegistersPoint = false;
                        foreach (Register register in Enum.GetValues<Register>()
                            .Where(r => DebuggingProcessor.Registers[(int)r] == (ulong)address))
                        {
                            if (!anyRegistersPoint)
                            {
                                // First pointer message is separated by 2 newlines instead of 1
                                tooltip += '\n';
                                anyRegistersPoint = true;
                            }
                            tooltip += $"\n{register} points here";
                        }

                        string dataText = data.ToString("X2");
                        IBrush foreground = programState.PersistentMemoryEdits.ContainsKey((ulong)address)
                            ? Brushes.Gold  // Address is persistently edited
                            : sameAddress && dataText != dataBlock.Text
                                ? Brushes.LightCoral  // Data changed
                                : anyRegistersPoint
                                    ? Brushes.LawnGreen  // Data pointed to by register
                                    : programState.SavedAddresses.ContainsKey((ulong)address)
                                        ? Brushes.Violet  // Address is saved
                                        : watchedAddresses.Contains((ulong)address)
                                            ? Brushes.Turquoise  // Data watched
                                            : Brushes.White;

                        dataBlock.IsVisible = true;
                        dataBlock.Text = dataText;
                        ToolTip.SetTip(dataBlock, tooltip);
                        dataBlock.Background = background;
                        dataBlock.Foreground = foreground;
                        dataBlock.Tag = (ulong)address;
                        ((ContextMenus.MemoryContextMenu)dataBlock.ContextMenu!).Address = (ulong)address;

                        asciiBlock.IsVisible = true;
                        // >= ' ' and <= '~'
                        asciiBlock.Text = data is >= 32 and <= 126 ? ((char)data).ToString() : ".";
                        ToolTip.SetTip(asciiBlock, tooltip);
                        asciiBlock.Background = background;
                        asciiBlock.Foreground = foreground;
                        asciiBlock.Tag = (ulong)address;
                        ((ContextMenus.MemoryContextMenu)asciiBlock.ContextMenu!).Address = (ulong)address;
                    }
                }
            }
        }

        public void UpdateHeapStatsView()
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            long memorySize = DebuggingProcessor.Memory.LongLength;
            IReadOnlyList<Range> mappedRanges = DebuggingProcessor.MappedMemoryRanges;
            long programSize = mappedRanges[0].Length;
            long stackSize = mappedRanges[^1].Length;
            long freeMemory =
                memorySize - programSize - stackSize - mappedRanges.Skip(1).SkipLast(1).Sum(r => r.Length);

            List<Range> freeBlocks = new();
            long largestFree = -1;
            for (int i = 0; i < mappedRanges.Count - 1; i++)
            {
                if (mappedRanges[i].End != mappedRanges[i + 1].Start)
                {
                    Range newRange;
                    try
                    {
                        newRange = new(mappedRanges[i].End, mappedRanges[i + 1].Start);
                    }
                    catch (ArgumentException)
                    {
                        return;
                    }
                    freeBlocks.Add(newRange);
                    if (newRange.Length > largestFree)
                    {
                        largestFree = newRange.Length;
                    }
                }
            }

            totalMemoryBlock.Text = $"Total Memory: {memorySize:N0} bytes";
            totalFreeMemoryBlock.Text = $"Total free Memory: {freeMemory:N0} bytes";

            freeBlocksBlock.Text = $"Number of free blocks: {freeBlocks.Count:N0}";
            largestFreeBlockBlock.Text = $"Largest free contiguous block: {largestFree:N0} bytes " +
                $"({100d - (double)largestFree / freeMemory * 100d:N2}% fragmentation)";

            allocatedBlocksBlock.Text = $"Number of allocated blocks: {mappedRanges.Count - 2:N0}";
            allocatedSizeBlock.Text = $"Total size of allocated blocks: {mappedRanges.Skip(1).SkipLast(1).Sum(m => m.Length):N0} bytes";

            stackSizeBlock.Text = $"Stack size: {stackSize:N0} bytes";
            programSizeBlock.Text = $"Program size: {programSize:N0} bytes";

            memoryGraph.Children.Clear();

            double memoryGraphWidth = heapStatsPanel.Bounds.Width - 40;
            if (memoryGraphWidth <= 0)
            {
                return;
            }
            double widthPerByte = memoryGraphWidth / memorySize;
            // Iterate over both mapped and unmapped ranges
            foreach ((Range range, bool mapped) in mappedRanges
                .Select(r => (r, true)).Concat(freeBlocks.Select(b => (b, false))).OrderBy(b => b.Item1.Start))
            {
                double widthWithoutBorder = widthPerByte * range.Length - 1;
                if (widthWithoutBorder < 0)
                {
                    continue;
                }

                Rectangle rect = new()
                {
                    Fill = mapped ? Brushes.Red : Brushes.LawnGreen,
                    Width = widthWithoutBorder,
                    Height = 32
                };
                ToolTip.SetTip(rect, $"{(mapped ? "Mapped" : "Unmapped")}" +
                    $"\nSize: {range.Length:N0} bytes" +
                    $"\nStart: {range.Start:X16}" +
                    $"\nEnd: {range.LastIndex:X16}");
                memoryGraph.Children.Add(rect);

                rect = new Rectangle()
                {
                    Fill = Brushes.Black,
                    Width = 1,
                    Height = 32
                };
                ToolTip.SetTip(rect, $"{(mapped ? "Mapped" : "Unmapped")}" +
                    $"\nSize: {range.Length:N0} bytes" +
                    $"\nStart: {range.Start:X16}" +
                    $"\nEnd: {range.LastIndex:X16}");
                memoryGraph.Children.Add(rect);
            }
        }

        public void UpdateCallStackView()
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            callStackAddresses.Children.Clear();
            callStackLabels.Children.Clear();

            ulong callStackSize = DebuggingProcessor.UseV1CallStack ? 24UL : 16UL;

            callStackAddresses.Children.Add(new TextBlock()
            {
                Text = "<current frame>",
                Foreground = Brushes.White,
                FontFamily = codeFont,
                Margin = new Thickness(5, 1, 5, 0)
            });

            ulong currentAddress = DebuggingProcessor.Registers[(int)Register.rpo];
            List<KeyValuePair<string, ulong>> currentLabels = programState.Labels.Where(kv => kv.Value <= currentAddress).ToList();
            if (currentLabels.Count >= 1)
            {
                KeyValuePair<string, ulong> closestPriorLabel = currentLabels.MaxBy(kv => kv.Value);
                callStackLabels.Children.Add(new TextBlock()
                {
                    Text = $":{closestPriorLabel.Key} + 0x{currentAddress - closestPriorLabel.Value:X}",
                    Foreground = Brushes.White,
                    FontFamily = codeFont,
                    Margin = new Thickness(5, 1, 5, 0)
                });
            }

            foreach (ulong stackBase in EnumerateStackBases())
            {
                ulong returnAddress = DebuggingProcessor.ReadMemoryQWord(stackBase + callStackSize - 8);

                ContextMenus.StackContextMenu contextMenu = new(returnAddress);
                contextMenu.LabelAdded += ContextMenu_LabelAddedWithAddress;
                contextMenu.AddressSaved += ContextMenu_AddressSaved;
                contextMenu.ProgramScrolled += ContextMenu_ProgramScrolled;
                contextMenu.MemoryScrolled += ContextMenu_MemoryScrolled;

                callStackAddresses.Children.Add(new TextBlock()
                {
                    Text = returnAddress.ToString("X16"),
                    Foreground = Brushes.White,
                    FontFamily = codeFont,
                    Margin = new Thickness(5, 1, 5, 0),
                    ContextMenu = contextMenu
                });

                List<KeyValuePair<string, ulong>> priorLabels = programState.Labels.Where(kv => kv.Value <= returnAddress).ToList();
                if (priorLabels.Count >= 1)
                {
                    KeyValuePair<string, ulong> closestPriorLabel = priorLabels.MaxBy(kv => kv.Value);
                    callStackLabels.Children.Add(new TextBlock()
                    {
                        Text = $":{closestPriorLabel.Key} + 0x{returnAddress - closestPriorLabel.Value:X}",
                        Foreground = Brushes.White,
                        FontFamily = codeFont,
                        Margin = new Thickness(5, 1, 5, 0),
                        ContextMenu = contextMenu
                    });
                }
            }
        }

        public void UpdateStackView()
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            currentlyRenderedStackItems.Clear();
            stackBracketCanvas.Children.Clear();

            ulong callStackSize = DebuggingProcessor.UseV1CallStack ? 24UL : 16UL;
            // Get the number of items in the stack
            stackScroll.Maximum = Math.Floor(
                ((ulong)DebuggingProcessor.Memory.Length - DebuggingProcessor.Registers[(int)Register.rso]) / 8d);

            // Get the base of every stack frame on the call-stack
            HashSet<ulong> stackBases = EnumerateStackBases().ToHashSet();

            ulong startAddress = DebuggingProcessor.Registers[(int)Register.rso] + ((ulong)stackScroll.Value * 8);
            for (int i = 0; i < stackValuePanel.Children.Count; i++)
            {
                ulong address = startAddress + ((ulong)i * 8);
                if (address > (ulong)DebuggingProcessor!.Memory.Length - 8)
                {
                    stackAddressesPanel.Children[i].IsVisible = false;
                    stackValuePanel.Children[i].IsVisible = false;
                }
                else
                {
                    currentlyRenderedStackItems[address] = i;

                    TextBlock addressBlock = (TextBlock)stackAddressesPanel.Children[i];
                    addressBlock.IsVisible = true;
                    addressBlock.Text = address.ToString("X16");
                    addressBlock.Foreground = address == DebuggingProcessor.Registers[(int)Register.rso]
                        ? Brushes.LightCoral
                        : Brushes.White;
                    ((ContextMenus.StackContextMenu)addressBlock.ContextMenu!).Address = address;

                    TextBlock valueBlock = (TextBlock)stackValuePanel.Children[i];
                    valueBlock.IsVisible = true;
                    if (stackBases.Contains(address) && address <= (ulong)DebuggingProcessor.Memory.Length - callStackSize)
                    {
                        // Decode return information
                        if (callStackSize == 24)
                        {
                            // V1 call stack compatibility
                            valueBlock.Text = $"Return rso to {DebuggingProcessor.ReadMemoryQWord(address):X16}";
                            valueBlock.Foreground = Brushes.LightGreen;
                            ((ContextMenus.StackContextMenu)valueBlock.ContextMenu!).Address = address;

                            address += 8;
                            i++;
                        }

                        if (i < stackValuePanel.Children.Count)
                        {
                            currentlyRenderedStackItems[address] = i;
                            valueBlock = (TextBlock)stackValuePanel.Children[i];
                            valueBlock.IsVisible = true;
                            valueBlock.Text = $"Return rsb to {DebuggingProcessor.ReadMemoryQWord(address):X16}";
                            valueBlock.Foreground = Brushes.LightGreen;
                            ((ContextMenus.StackContextMenu)valueBlock.ContextMenu!).Address = address;

                            addressBlock = (TextBlock)stackAddressesPanel.Children[i];
                            addressBlock.IsVisible = true;
                            addressBlock.Text = address.ToString("X16");
                            ((ContextMenus.StackContextMenu)addressBlock.ContextMenu!).Address = address;

                            address += 8;
                            i++;
                        }

                        if (i < stackValuePanel.Children.Count)
                        {
                            currentlyRenderedStackItems[address] = i;
                            valueBlock = (TextBlock)stackValuePanel.Children[i];
                            valueBlock.IsVisible = true;
                            valueBlock.Text = $"Return rpo to {DebuggingProcessor.ReadMemoryQWord(address):X16}";
                            valueBlock.Foreground = Brushes.LightGreen;
                            ((ContextMenus.StackContextMenu)valueBlock.ContextMenu!).Address = address;

                            addressBlock = (TextBlock)stackAddressesPanel.Children[i];
                            addressBlock.IsVisible = true;
                            addressBlock.Text = address.ToString("X16");
                            ((ContextMenus.StackContextMenu)addressBlock.ContextMenu!).Address = address;
                        }
                    }
                    else
                    {
                        valueBlock.Text = DebuggingProcessor.ReadMemoryQWord(address).ToString("X16");
                        valueBlock.Foreground = Brushes.White;
                        ((ContextMenus.StackContextMenu)valueBlock.ContextMenu!).Address = address;
                    }
                }
            }

            UpdateStackBrackets();
        }

        private void UpdateStackBrackets()
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            ulong callStackSize = DebuggingProcessor.UseV1CallStack ? 24UL : 16UL;
            ulong stackFrameTop = DebuggingProcessor.Registers[(int)Register.rso];

            ulong startAddress = stackFrameTop + ((ulong)stackScroll.Value * 8);
            ulong endAddress = startAddress + (((ulong)stackScroll.ViewportSize - 1) * 8);

            bool currentFrame = true;
            foreach (ulong stackBase in EnumerateStackBases())
            {
                ulong stackFrameBottom = stackBase + callStackSize - 8;

                try
                {
                    if (stackFrameBottom < startAddress)
                    {
                        continue;
                    }
                    if (stackFrameTop > endAddress)
                    {
                        break;
                    }

                    IBrush colour = currentFrame ? Brushes.LawnGreen : Brushes.LightCoral;

                    double startY;
                    bool drawStartLine;
                    if (currentlyRenderedStackItems.TryGetValue(stackFrameTop, out int startIndex))
                    {
                        startY = startIndex * lineHeight + jumpArrowOffset + 0.5;
                        drawStartLine = true;
                    }
                    else
                    {
                        startY = 0;
                        drawStartLine = false;
                    }

                    double endY;
                    bool drawEndLine;
                    if (currentlyRenderedStackItems.TryGetValue(stackFrameBottom, out int endIndex))
                    {
                        endY = endIndex * lineHeight + jumpArrowOffset + 0.5;
                        drawEndLine = true;
                    }
                    else
                    {
                        endY = stackGrid.Bounds.Height;
                        drawEndLine = false;
                    }

                    double innerX = stackBracketCanvas.Bounds.Width - 2 + 0.5;
                    double outerX = innerX - jumpArrowMinSize;

                    if (drawStartLine)
                    {
                        stackBracketCanvas.Children.Add(new Line()
                        {
                            StartPoint = new Point(innerX, startY),
                            EndPoint = new Point(outerX, startY),
                            StrokeThickness = 3,
                            Stroke = colour
                        });
                    }

                    stackBracketCanvas.Children.Add(new Line()
                    {
                        StartPoint = new Point(outerX, startY),
                        EndPoint = new Point(outerX, endY),
                        StrokeThickness = 3,
                        Stroke = colour
                    });

                    if (drawEndLine)
                    {
                        stackBracketCanvas.Children.Add(new Line()
                        {
                            StartPoint = new Point(innerX, endY),
                            EndPoint = new Point(outerX, endY),
                            StrokeThickness = 3,
                            Stroke = colour
                        });
                    }
                }
                finally
                {
                    stackFrameTop = stackFrameBottom + 8;
                    currentFrame = false;
                }
            }
        }

        public void ReloadDisassemblyView()
        {
            programBytesPanel.Children.Clear();
            programBreakpointsPanel.Children.Clear();
            programLinesPanel.Children.Clear();
            programLabelsPanel.Children.Clear();
            programCodePanel.Children.Clear();

            int lineCount = (int)(programGrid.Bounds.Height / lineHeight);
            for (int i = 0; i < lineCount; i++)
            {
                ContextMenus.ProgramContextMenu contextMenu = new();
                contextMenu.AddressSaved += ContextMenu_AddressSaved;
                contextMenu.LabelAdded += ContextMenu_LabelAddedWithAddress;
                contextMenu.Jumped += ContextMenu_Jumped;
                contextMenu.BreakpointToggled += ContextMenu_BreakpointToggled;
                contextMenu.Edited += ContextMenu_Edited;
                contextMenu.MemoryScrolled += ContextMenu_MemoryScrolled;
                contextMenu.AddressCopied += ContextMenu_AddressCopied;

                BreakpointButton breakpointButton = new()
                {
                    Height = lineHeight,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Stretch,
                    ContextMenu = contextMenu
                };
                breakpointButton.IsCheckedChanged += BreakpointButton_IsCheckedChanged;
                programBreakpointsPanel.Children.Add(breakpointButton);
                programBytesPanel.Children.Add(new TextBlock()
                {
                    Foreground = Brushes.Gray,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(5, 0, 5, 0),
                    FontFamily = codeFont,
                    Height = lineHeight,
                    ContextMenu = contextMenu
                });
                programLinesPanel.Children.Add(new TextBlock()
                {
                    Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    FontFamily = codeFont,
                    Height = lineHeight,
                    ContextMenu = contextMenu
                });
                programLabelsPanel.Children.Add(new TextBlock()
                {
                    Foreground = highlighter.LabelDefinitionColor,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(5, 0, 5, 0),
                    FontFamily = codeFont,
                    Height = lineHeight,
                    ContextMenu = contextMenu
                });
                programCodePanel.Children.Add(new TextBlock()
                {
                    Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(5, 0, 0, 0),
                    FontFamily = codeFont,
                    Height = lineHeight,
                    ContextMenu = contextMenu
                });
            }

            programScroll.ViewportSize = lineCount;

            UpdateDisassemblyView();
        }

        public void ReloadMemoryView()
        {
            int currentLineCount = memoryAddressPanel.Children.Count;
            int lineCount = (int)(memoryDataRow.ActualHeight / lineHeight);

            if (lineCount == 0)
            {
                memoryAddressPanel.Children.Clear();
                foreach (StackPanel panel in memoryBytePanels.Concat(memoryAsciiPanels))
                {
                    panel.Children.Clear();
                }
            }
            else if (currentLineCount > lineCount)
            {
                memoryAddressPanel.Children.RemoveRange(lineCount - 1, currentLineCount - lineCount);
                foreach (StackPanel panel in memoryBytePanels.Concat(memoryAsciiPanels))
                {
                    panel.Children.RemoveRange(lineCount - 1, currentLineCount - lineCount);
                }
            }

            for (int i = currentLineCount; i < lineCount; i++)
            {
                memoryAddressPanel.Children.Add(new TextBlock()
                {
                    Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    FontFamily = codeFont,
                    Height = lineHeight
                });

                foreach (StackPanel panel in memoryBytePanels.Concat(memoryAsciiPanels))
                {
                    ContextMenus.MemoryContextMenu contextMenu = new();
                    contextMenu.AddressSaved += ContextMenu_AddressSaved;
                    contextMenu.LabelAdded += ContextMenu_LabelAddedWithAddress;
                    contextMenu.ProgramScrolled += ContextMenu_ProgramScrolled;
                    contextMenu.Value8WatchAdded += MemoryContextMenu_Value8WatchAdded;
                    contextMenu.Value16WatchAdded += MemoryContextMenu_Value16WatchAdded;
                    contextMenu.Value32WatchAdded += MemoryContextMenu_Value32WatchAdded;
                    contextMenu.Value64WatchAdded += MemoryContextMenu_Value64WatchAdded;
                    contextMenu.Change8WatchAdded += MemoryContextMenu_Change8WatchAdded;
                    contextMenu.Change16WatchAdded += MemoryContextMenu_Change16WatchAdded;
                    contextMenu.Change32WatchAdded += MemoryContextMenu_Change32WatchAdded;
                    contextMenu.Change64WatchAdded += MemoryContextMenu_Change64WatchAdded;
                    contextMenu.Edited8 += MemoryContextMenu_Edited8;
                    contextMenu.PersistentEdited8 += MemoryContextMenu_PersistentEdited8;
                    contextMenu.Edited16 += MemoryContextMenu_Edited16;
                    contextMenu.PersistentEdited16 += MemoryContextMenu_PersistentEdited16;
                    contextMenu.Edited32 += MemoryContextMenu_Edited32;
                    contextMenu.PersistentEdited32 += MemoryContextMenu_PersistentEdited32;
                    contextMenu.Edited64 += MemoryContextMenu_Edited64;
                    contextMenu.PersistentEdited64 += MemoryContextMenu_PersistentEdited64;
                    contextMenu.AddressCopied += ContextMenu_AddressCopied;
                    contextMenu.ValueCopied += MemoryContextMenu_ValueCopied;

                    TextBlock dataBlock = new()
                    {
                        Foreground = Brushes.White,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        FontFamily = codeFont,
                        Height = lineHeight,
                        ContextMenu = contextMenu
                    };
                    dataBlock.PointerPressed += MemoryBlock_PointerPressed;
                    panel.Children.Add(dataBlock);
                }
            }

            memoryScroll.ViewportSize = lineCount;

            UpdateMemoryView();
        }

        public void ReloadStackView()
        {
            stackAddressesPanel.Children.Clear();
            stackValuePanel.Children.Clear();

            int lineCount = (int)(stackGrid.Bounds.Height / lineHeight);
            for (int i = 0; i < lineCount; i++)
            {
                ContextMenus.StackContextMenu contextMenu = new();
                contextMenu.AddressSaved += ContextMenu_AddressSaved;
                contextMenu.LabelAdded += ContextMenu_LabelAddedWithAddress;
                contextMenu.ProgramScrolled += ContextMenu_ProgramScrolled;
                contextMenu.MemoryScrolled += ContextMenu_MemoryScrolled;

                stackAddressesPanel.Children.Add(new TextBlock()
                {
                    Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    FontFamily = codeFont,
                    Height = lineHeight,
                    ContextMenu = contextMenu
                });
                stackValuePanel.Children.Add(new TextBlock()
                {
                    Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(5, 0, 0, 0),
                    FontFamily = codeFont,
                    Height = lineHeight,
                    ContextMenu = contextMenu
                });
            }

            stackScroll.ViewportSize = lineCount;

            UpdateStackView();
        }

        public void UpdateRunningState(RunningState state)
        {
            switch (state)
            {
                case RunningState.Stopped:
                    runningStatusText.Foreground = Brushes.Red;
                    runningStatusText.Text = "Stopped";
                    break;
                case RunningState.Paused:
                    runningStatusText.Foreground = Brushes.Orange;
                    runningStatusText.Text = "Paused";
                    break;
                case RunningState.Running:
                    runningStatusText.Foreground = Brushes.LawnGreen;
                    runningStatusText.Text = "Running";
                    break;
                case RunningState.AwaitingInput:
                    runningStatusText.Foreground = Brushes.Cyan;
                    runningStatusText.Text = "Awaiting Input";
                    break;
                default:
                    runningStatusText.Foreground = Brushes.White;
                    runningStatusText.Text = "Unknown";
                    break;
            }
        }

        public void Dispose()
        {
            cancellationTokenSource.Cancel();
            cancellationTokenSource.Dispose();
            GC.SuppressFinalize(this);
        }

        private async Task CreateLabelPromptName(ulong address)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            string? name = await PromptStringInput(
                "Enter the name of the new label", "New Label");
            if (name is null)
            {
                return;
            }

            if (!programState.Labels.TryAdd(name, address))
            {
                await ShowErrorDialog(
                    $"A label with the name \"{name}\" already exists", "Label Creation Failed");
            }
        }

        private async Task SaveAddressPromptName(ulong address)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            string? name = await PromptStringInput(
                "Enter a description for the saved address (optional)", "Save Address");
            if (name is null)
            {
                return;
            }

            programState.SavedAddresses[address] = name;
        }

        private void DrawJumpArrow(ulong startAddress, ulong targetAddress, JumpArrowStyle style, int indentationIndex)
        {
            if (!currentlyRenderedInstructions.TryGetValue(startAddress, out int startIndex))
            {
                return;
            }

            bool upwards = targetAddress < startAddress;

            bool drawEndLine;
            double targetY;
            if (currentlyRenderedInstructions.TryGetValue(targetAddress, out int targetIndex))
            {
                drawEndLine = true;
                targetY = targetIndex * lineHeight + jumpArrowOffset + 0.5;
            }
            else
            {
                drawEndLine = false;
                targetY = upwards ? 0 : programJumpArrowCanvas.Bounds.Height - jumpArrowHeadSize + 0.5;
            }

            double startY = startIndex * lineHeight + jumpArrowOffset + 0.5;
            double innerX = programJumpArrowCanvas.Bounds.Width - 2 + 0.5;
            double outerX = innerX - jumpArrowMinSize - (indentationIndex * jumpArrowSpacing);

            double arrowThickness = style is JumpArrowStyle.UnconditionalWillJump or JumpArrowStyle.ConditionalSatisfiedWillJump ? 3 : 1;
            IBrush arrowColor = style is
                JumpArrowStyle.Unconditional
                or JumpArrowStyle.UnconditionalWillJump
                or JumpArrowStyle.ConditionalUnsatisfied
                    ? Brushes.DarkGray
                    : Brushes.Red;
            AvaloniaList<double> arrowDashArray = style is
                JumpArrowStyle.ConditionalSatisfied
                or JumpArrowStyle.ConditionalSatisfiedWillJump
                or JumpArrowStyle.ConditionalUnsatisfied
                    ? new AvaloniaList<double>(2, 2)
                    : new AvaloniaList<double>();

            programJumpArrowCanvas.Children.Add(new Line()
            {
                StartPoint = new Point(innerX, startY),
                EndPoint = new Point(outerX, startY),
                StrokeThickness = arrowThickness,
                Stroke = arrowColor,
                StrokeDashArray = arrowDashArray
            });
            programJumpArrowCanvas.Children.Add(new Line()
            {
                StartPoint = new Point(outerX, startY),
                EndPoint = new Point(outerX, targetY),
                StrokeThickness = arrowThickness,
                Stroke = arrowColor,
                StrokeDashArray = arrowDashArray
            });
            if (drawEndLine)
            {
                programJumpArrowCanvas.Children.Add(new Line()
                {
                    StartPoint = new Point(outerX, targetY),
                    EndPoint = new Point(innerX, targetY),
                    StrokeThickness = arrowThickness,
                    Stroke = arrowColor,
                    StrokeDashArray = arrowDashArray
                });
                // Arrow line head
                programJumpArrowCanvas.Children.Add(new Line()
                {
                    StartPoint = new Point(innerX, targetY + 1),
                    EndPoint = new Point(innerX - jumpArrowHeadSize, targetY - jumpArrowHeadSize + 1),
                    StrokeThickness = arrowThickness,
                    Stroke = arrowColor
                });
                programJumpArrowCanvas.Children.Add(new Line()
                {
                    StartPoint = new Point(innerX, targetY + 1),
                    EndPoint = new Point(innerX - jumpArrowHeadSize, targetY + jumpArrowHeadSize + 1),
                    StrokeThickness = arrowThickness,
                    Stroke = arrowColor
                });
            }
            else
            {
                // Arrow line head
                programJumpArrowCanvas.Children.Add(new Line()
                {
                    StartPoint = new Point(outerX, targetY),
                    EndPoint = new Point(
                        outerX - jumpArrowHeadSize, targetY + (upwards ? jumpArrowHeadSize : -jumpArrowHeadSize)),
                    StrokeThickness = arrowThickness,
                    Stroke = arrowColor
                });
                programJumpArrowCanvas.Children.Add(new Line()
                {
                    StartPoint = new Point(outerX, targetY),
                    EndPoint = new Point(
                        outerX + jumpArrowHeadSize, targetY + (upwards ? jumpArrowHeadSize : -jumpArrowHeadSize)),
                    StrokeThickness = arrowThickness,
                    Stroke = arrowColor
                });
            }
        }

        private void DrawPointerArrow(Register register, ulong targetAddress, int startIndentationIndex)
        {
            if (!currentlyRenderedInstructions.TryGetValue(targetAddress, out int targetIndex))
            {
                return;
            }

            int indentationIndex = currentlyRenderedPointerArrows.GetValueOrDefault(targetAddress);

            double innerX = programJumpArrowCanvas.Bounds.Width - 2 + 0.5;
            double outerX = innerX - jumpArrowMinSize -
                ((startIndentationIndex + indentationIndex) * jumpArrowSpacing * 2);
            double targetY = targetIndex * lineHeight + jumpArrowOffset + 0.5;

            // We only need to draw the arrow for 1 register per address
            if (currentlyRenderedPointerArrows.TryAdd(targetAddress, 0))
            {
                programJumpArrowCanvas.Children.Add(new Line()
                {
                    StartPoint = new Point(outerX, targetY),
                    EndPoint = new Point(innerX, targetY),
                    StrokeThickness = 1,
                    Stroke = Brushes.LimeGreen
                });
                // Arrow line head
                programJumpArrowCanvas.Children.Add(new Line()
                {
                    StartPoint = new Point(innerX, targetY),
                    EndPoint = new Point(innerX - jumpArrowHeadSize, targetY - jumpArrowHeadSize),
                    StrokeThickness = 1,
                    Stroke = Brushes.LimeGreen
                });
                programJumpArrowCanvas.Children.Add(new Line()
                {
                    StartPoint = new Point(innerX, targetY),
                    EndPoint = new Point(innerX - jumpArrowHeadSize, targetY + jumpArrowHeadSize),
                    StrokeThickness = 1,
                    Stroke = Brushes.LimeGreen
                });
            }
            currentlyRenderedPointerArrows[targetAddress]++;

            Label registerNameLabel = new()
            {
                Content = register.ToString(),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                FontFamily = codeFont,
                FontSize = 10,
                Padding = new Thickness(0),
                Background = Brushes.White,
                Foreground = Brushes.Green,
                Width = jumpArrowSpacing * 2,
                Height = lineHeight
            };
            Canvas.SetTop(registerNameLabel, targetIndex * lineHeight);
            Canvas.SetRight(registerNameLabel, innerX - outerX);
            programJumpArrowCanvas.Children.Add(registerNameLabel);
        }

        private void CreateBreakpointAtCurrentOffset()
        {
            if (DebuggingProcessor is null || (processorRunner?.IsBusy ?? true))
            {
                return;
            }
            _ = programState.Breakpoints.Add(new RegisterValueBreakpoint(Register.rpo, DebuggingProcessor.Registers[(int)Register.rpo]));
            UpdateAllInformation();
        }

        private void ApplyPersistentEdits()
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            foreach ((Register register, ulong value) in programState.PersistentRegisterEdits)
            {
                DebuggingProcessor.Registers[(int)register] = value;
            }
            foreach ((ulong address, byte value) in programState.PersistentMemoryEdits)
            {
                DebuggingProcessor.Memory[address] = value;
            }
        }

        private async Task OnBreak(BackgroundRunner sender, bool halt)
        {
            if (DebuggingProcessor is null || !ReferenceEquals(processorRunner, sender))
            {
                return;
            }

            ulong newAddress = DebuggingProcessor.Registers[(int)Register.rpo];
            if (newAddress >= (ulong)DebuggingProcessor.Memory.Length)
            {
                await ShowErrorDialog(
                    "The rpo register does not contain a valid memory address", "Invalid Program Offset");
                UnloadExecutable();
                return;
            }
            DisassembleFromProgramOffset(newAddress);
            ScrollToProgramOffset(newAddress);
            UpdateRunningState(consoleInput.EmptyReadAttempt ? RunningState.AwaitingInput : RunningState.Paused);
            UpdateAllInformation();
            if (halt)
            {
                UnloadExecutable();
            }
        }

        private Task OnInstructionExecution(BackgroundRunner sender)
        {
            if (DebuggingProcessor is null || !ReferenceEquals(processorRunner, sender))
            {
                return Task.CompletedTask;
            }

            ApplyPersistentEdits();
            return Task.CompletedTask;
        }

        private async Task OnException(BackgroundRunner sender, Exception exception)
        {
            if (!ReferenceEquals(processorRunner, sender))
            {
                return;
            }

            await ShowErrorDialog($"{exception.GetType()}: {exception.Message}", "AssEmbly Exception");

            UpdateAllInformation();
            UnloadExecutable();
        }

        private async Task ShowErrorDialog(string message, string title)
        {
            DialogPopup popup = new(message, title, DialogPopup.ErrorIcon);
            await popup.ShowDialog(this);
        }

        private async Task<long?> PromptNumberInput(string message, string title)
        {
            DialogPopup popup = new(message, title, DialogPopup.QuestionIcon, true);

            if (!await popup.ShowDialog<bool>(this))
            {
                return null;
            }

            try
            {
                string text = Assembler.CleanLine(popup.InputText);
                if (text.StartsWith('\''))
                {
                    int index = 0;
                    int endIndex = text.Length - 1;
                    text = Assembler.PreParseStringLiteral(text, ref index);
                    if (index != endIndex)
                    {
                        throw new Exception("There cannot be any characters after a character literal.");
                    }
                }
                _ = Assembler.ParseLiteral(text, false, out ulong parsedNumber);
                return (long)parsedNumber;
            }
            catch (Exception exception)
            {
                await ShowErrorDialog("The entered value was invalid.\n" + exception.Message, "Invalid Value");
                return null;
            }
        }

        private async Task<string?> PromptStringInput(string message, string title)
        {
            DialogPopup popup = new(message, title, DialogPopup.QuestionIcon, true);

            if (!await popup.ShowDialog<bool>(this))
            {
                return null;
            }

            return popup.InputText;
        }

        private async Task PromptInstructionPatch(ulong address, bool continuous)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            while (continuous && address < (ulong)DebuggingProcessor.Memory.Length)
            {
                string currentLine;
                ulong instructionSize;
                if (disassembledLines.TryGetValue(address, out (string Line, List<ulong> References) line))
                {
                    currentLine = line.Line;
                    instructionSize = (ulong)disassembledAddresses.First(a => a.Start == (long)address).Length;
                }
                else
                {
                    (currentLine, instructionSize, _, _) = Disassembler.DisassembleInstruction(
                        DebuggingProcessor.Memory.AsSpan((int)address), disassemblerOptions, false);
                }

                int proceedingNops = 0;
                while ((int)(address + instructionSize) + proceedingNops < DebuggingProcessor.Memory.Length
                    && DebuggingProcessor.Memory[(int)(address + instructionSize) + proceedingNops] == 0x01)
                {
                    proceedingNops++;
                }

                PatchDialog dialog = new(currentLine, address, (int)instructionSize + proceedingNops, (int)instructionSize, programState.Labels);
                if (!await dialog.ShowDialog<bool>(this) || dialog.AssemblyResult == PatchDialog.ResultType.Fail)
                {
                    return;
                }

                dialog.AssembledBytes.CopyTo(DebuggingProcessor.Memory, (long)address);
                for (int i = dialog.AssembledBytes.Length; i < (int)instructionSize; i++)
                {
                    DebuggingProcessor.Memory[(int)address + i] = 0x01; // NOP
                }

                DisassembleFromProgramOffset(address, true);
                UpdateAllInformation();

                address += (ulong)dialog.AssembledBytes.Length;
            }
        }

        private async Task PromptOpenExecutableFile()
        {
            IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions()
            {
                AllowMultiple = false,
                Title = "Open Executable",
                FileTypeFilter = new List<FilePickerFileType>()
                {
                    new("Assembled AssEmbly Programs")
                    {
                        Patterns = new List<string>() { "*.aap" }
                    },
                    new("All file types")
                    {
                        Patterns = new List<string>() { "*" }
                    }
                }
            });
            if (files.Count > 0)
            {
                await LoadExecutable(files[0].Path.LocalPath);
            }
        }

        private async Task PromptOpenRawExecutableFile()
        {
            IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions()
            {
                AllowMultiple = false,
                Title = "Open Raw Executable",
                FileTypeFilter = new List<FilePickerFileType>()
                {
                    new("All file types")
                    {
                        Patterns = new List<string>() { "*" }
                    }
                }
            });
            if (files.Count > 0)
            {
                await LoadRawExecutable(files[0].Path.LocalPath);
            }
        }

        private async Task PromptOpenADIFile()
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions()
            {
                AllowMultiple = false,
                Title = "Open Debug Information File",
                FileTypeFilter = new List<FilePickerFileType>()
                {
                    new("AssEmbly Debug Information")
                    {
                        Patterns = new List<string>() { "*.adi" }
                    },
                    new("All file types")
                    {
                        Patterns = new List<string>() { "*" }
                    }
                }
            });
            if (files.Count > 0)
            {
                await LoadADI(files[0].Path.LocalPath);
            }
        }

        private async Task PromptScrollToProgramOffset()
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            long? address = await PromptNumberInput("Enter program offset to scroll to", "Enter Offset");
            if (address is not null)
            {
                ScrollToProgramOffset((ulong)address);
                // Switch to program view
                mainTabControl.SelectedIndex = 0;
            }
        }

        private async Task PromptScrollAndSelectMemoryOffset()
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            long? address = await PromptNumberInput("Enter memory address to scroll to", "Enter Address");
            if (address is not null)
            {
                ScrollAndSelectMemoryOffset((ulong)address);
                // Switch to memory view
                memoryTabControl.SelectedIndex = 0;
            }
        }

        private async Task PromptCreateLabelAtCurrentOffset()
        {
            if (DebuggingProcessor is null || (processorRunner?.IsBusy ?? true))
            {
                return;
            }

            await CreateLabelPromptName(DebuggingProcessor.Registers[(int)Register.rpo]);

            UpdateAllInformation();
        }

        private async Task PromptPatchCurrentInstruction()
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            await PromptInstructionPatch(DebuggingProcessor.Registers[(int)Register.rpo], true);

            UpdateAllInformation();
        }

        private async Task PromptSaveSelectedAddress()
        {
            if (DebuggingProcessor is null || (processorRunner?.IsBusy ?? true))
            {
                return;
            }

            await SaveAddressPromptName(SelectedMemoryAddress);

            UpdateAllInformation();
        }

        private IEnumerable<ulong> EnumerateStackBases()
        {
            if (DebuggingProcessor is null)
            {
                yield break;
            }

            ulong callStackSize = DebuggingProcessor.UseV1CallStack ? 24UL : 16UL;

            for (ulong stackBase = DebuggingProcessor.Registers[(int)Register.rsb];
                stackBase <= (ulong)DebuggingProcessor!.Memory.Length - callStackSize;
                // callStackSize - 16 has no effect (i.e. is 0) when not using V1 call stack compat
                stackBase = DebuggingProcessor.ReadMemoryQWord(stackBase + callStackSize - 16))
            {
                yield return stackBase;
            }
        }

        private async Task OpenAboutWindowDialog()
        {
            AboutWindow window = new();
            await window.ShowDialog(this);
        }

        private async void AboutItem_Click(object sender, RoutedEventArgs e)
        {
            await OpenAboutWindowDialog();
        }

        private async void OpenItem_Click(object sender, RoutedEventArgs e)
        {
            await PromptOpenExecutableFile();
        }

        private async void OpenRawItem_Click(object sender, RoutedEventArgs e)
        {
            await PromptOpenRawExecutableFile();
        }

        private void StepInItem_Click(object sender, RoutedEventArgs e)
        {
            StepIn();
        }

        private void StopItem_Click(object sender, RoutedEventArgs e)
        {
            UnloadExecutable();
        }

        private async void RestartItem_Click(object sender, RoutedEventArgs e)
        {
            await ReloadLastExecutable();
        }

        private void consoleOutputBlock_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            consoleScroll.ScrollToEnd();
        }

        private void programScroll_Scroll(object sender, Avalonia.Controls.Primitives.ScrollEventArgs e)
        {
            UpdateDisassemblyView();
        }

        private void ProgramGrid_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            ReloadDisassemblyView();
        }

        private void ProgramGrid_PointerWheelChanged(object sender, PointerWheelEventArgs e)
        {
            programScroll.Value -= Math.CopySign(programScroll.Bounds.Height / lineHeight / 4, e.Delta.Y);
            UpdateDisassemblyView();
        }

        private void MemoryGrid_PointerWheelChanged(object sender, PointerWheelEventArgs e)
        {
            memoryScroll.Value -= Math.CopySign(memoryScroll.Bounds.Height / lineHeight / 4, e.Delta.Y);
            UpdateMemoryView();
        }

        private void BreakItem_Click(object sender, RoutedEventArgs e)
        {
            BreakExecution();
        }

        private void ResumeItem_Click(object sender, RoutedEventArgs e)
        {
            ResumeExecution();
        }

        private void BreakpointButton_IsCheckedChanged(object? sender, RoutedEventArgs e)
        {
            if (DebuggingProcessor is null || sender is not BreakpointButton button)
            {
                return;
            }

            RegisterValueBreakpoint breakpoint = new(Register.rpo, button.Address);
            if (button.IsChecked ?? false)
            {
                _ = programState.Breakpoints.Add(breakpoint);
            }
            else
            {
                _ = programState.Breakpoints.Remove(breakpoint);
            }
        }

        private void BreakpointItem_Click(object sender, RoutedEventArgs e)
        {
            CreateBreakpointAtCurrentOffset();
        }

        private void MainTabControl_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded)
            {
                return;
            }

            switch (mainTabControl.SelectedIndex)
            {
                case 0:  // Program tab
                    UpdateDisassemblyView();
                    break;
                case 1:  // Breakpoint tab
                    UpdateBreakpointListView();
                    break;
                case 2:  // Regions tab
                    UpdateMemoryRegionListView();
                    break;
                case 3:  // Labels tab
                    UpdateLabelListView();
                    break;
                case 4:  // Heap stats tab
                    UpdateHeapStatsView();
                    break;
            }
        }

        private void MemoryTabControl_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded)
            {
                return;
            }

            switch (memoryTabControl.SelectedIndex)
            {
                case 0:  // Memory tab
                    UpdateMemoryView();
                    break;
                case 1:  // Memory watch tab
                    UpdateMemoryWatchListView();
                    break;
                case 2:  // Saved addresses tab
                    UpdateSavedAddressListView();
                    break;
                case 3:  // Persistent edits tab
                    UpdateMemoryEditListView();
                    break;
            }
        }

        private void RegisterTabControl_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded)
            {
                return;
            }

            switch (registerTabControl.SelectedIndex)
            {
                case 0:  // Register tab
                    UpdateRegistersView();
                    break;
                case 1:  // Register watch tab
                    UpdateRegisterWatchListView();
                    break;
                case 2:  // Persistent edits tab
                    UpdateRegisterEditListView();
                    break;
            }
        }

        private void InterfaceTabControl_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded)
            {
                return;
            }

            switch (interfaceTabControl.SelectedIndex)
            {
                case 1:  // Stack tab
                    UpdateStackView();
                    break;
                case 2:  // Callstack tab
                    UpdateCallStackView();
                    break;
            }
        }

        private void ContextMenu_BreakpointRemoved(ContextMenus.BreakpointListContextMenu sender)
        {
            if (sender.Breakpoint is null)
            {
                return;
            }

            _ = programState.Breakpoints.Remove(sender.Breakpoint);
            UpdateAllInformation();
        }

        private async void ContextMenu_BreakpointAdded(ContextMenus.BreakpointListContextMenu sender)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            long? value = await PromptNumberInput("Enter the address to break on", "New Breakpoint");
            if (value is null)
            {
                return;
            }
            _ = programState.Breakpoints.Add(new RegisterValueBreakpoint(Register.rpo, (ulong)value.Value));
            UpdateAllInformation();
        }

        private async void ADIItem_Click(object sender, RoutedEventArgs e)
        {
            await PromptOpenADIFile();
        }

        private async void ContextMenu_LabelAdded(ContextMenus.LabelListContextMenu sender)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            long? value = await PromptNumberInput("Enter the address to add a label to", "New Label");
            if (value is null)
            {
                return;
            }

            await CreateLabelPromptName((ulong)value);

            UpdateAllInformation();
        }

        private void ContextMenu_LabelRemoved(ContextMenus.LabelListContextMenu sender)
        {
            _ = programState.Labels.Remove(sender.LabelName);
            UpdateAllInformation();
        }

        private async void LabelItem_Click(object sender, RoutedEventArgs e)
        {
            await PromptCreateLabelAtCurrentOffset();
        }

        private void ContextMenu_LabelDisassembling(ContextMenus.LabelListContextMenu sender)
        {
            if (programState.Labels.TryGetValue(sender.LabelName, out ulong address))
            {
                DisassembleFromProgramOffset(address, true);
            }
            UpdateDisassemblyView();
        }

        private void DisassemblePartialItem_Click(object sender, RoutedEventArgs e)
        {
            DisassembleFromCurrentOffset();
        }

        private void DisassembleFullItem_Click(object sender, RoutedEventArgs e)
        {
            if (DebuggingProcessor is null || (processorRunner?.IsBusy ?? true))
            {
                return;
            }

            ReloadDisassembly();
        }

        private void StepOverItem_Click(object sender, RoutedEventArgs e)
        {
            StepOver();
        }

        private void StepOutItem_Click(object sender, RoutedEventArgs e)
        {
            StepOut();
        }

        private async void SaveAddressItem_Click(object sender, RoutedEventArgs e)
        {
            await PromptSaveSelectedAddress();
        }

        private async void ContextMenu_AddressAdded(ContextMenus.IAddressContextMenu sender)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            long? value = await PromptNumberInput("Enter the address to save", "Save Address");
            if (value is null)
            {
                return;
            }

            await SaveAddressPromptName((ulong)value);

            UpdateAllInformation();
        }

        private void ContextMenu_AddressRemoved(ContextMenus.IAddressContextMenu sender)
        {
            _ = programState.SavedAddresses.Remove(sender.Address);
            UpdateAllInformation();
        }

        private void ContextMenu_BreakpointToggled(ContextMenus.IAddressContextMenu sender)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            RegisterValueBreakpoint breakpoint = new(Register.rpo, sender.Address);
            if (!programState.Breakpoints.Add(breakpoint))
            {
                programState.Breakpoints.Remove(breakpoint);
            }
            UpdateAllInformation();
        }

        private void ContextMenu_Jumped(ContextMenus.IAddressContextMenu sender)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            DebuggingProcessor.Registers[(int)Register.rpo] = sender.Address;

            UpdateAllInformation();
        }

        private async void ContextMenu_LabelAddedWithAddress(ContextMenus.IAddressContextMenu sender)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            await CreateLabelPromptName(sender.Address);

            UpdateAllInformation();
        }

        private async void ContextMenu_AddressSaved(ContextMenus.IAddressContextMenu sender)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            await SaveAddressPromptName(sender.Address);

            UpdateAllInformation();
        }

        private async void PatchItem_Click(object sender, RoutedEventArgs e)
        {
            await PromptPatchCurrentInstruction();
        }

        private async void ContextMenu_Edited(ContextMenus.IAddressContextMenu sender)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            await PromptInstructionPatch(sender.Address, true);

            UpdateAllInformation();
        }

        private void programJumpArrowCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateDisassemblyView();
        }

        private void memoryScroll_Scroll(object sender, Avalonia.Controls.Primitives.ScrollEventArgs e)
        {
            UpdateMemoryView();
        }

        private void MemoryGrid_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            ReloadMemoryView();
        }

        private void MemoryBlock_PointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (e.Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed || sender is null)
            {
                return;
            }

            SelectedMemoryAddress = (ulong)(((Control)sender).Tag ?? 0);
            UpdateMemoryView();
        }

        private void ContextMenu_MemoryScrolled(ContextMenus.IAddressContextMenu sender)
        {
            ScrollAndSelectMemoryOffset(sender.Address);
            // Switch to memory view
            memoryTabControl.SelectedIndex = 0;
        }

        private void ContextMenu_ProgramScrolled(ContextMenus.IAddressContextMenu sender)
        {
            ScrollToProgramOffset(sender.Address);
            // Switch to program view
            mainTabControl.SelectedIndex = 0;
        }

        private void heapStatsPanel_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateHeapStatsView();
        }

        private async void GoToProgramItem_Click(object sender, RoutedEventArgs e)
        {
            await PromptScrollToProgramOffset();
        }

        private async void GoToMemoryItem_Click(object sender, RoutedEventArgs e)
        {
            await PromptScrollAndSelectMemoryOffset();
        }

        private async void RegisterContextMenu_AddressSaved(ContextMenus.RegisterContextMenu sender)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            await SaveAddressPromptName(DebuggingProcessor.Registers[(int)sender.RepresentedRegister]);

            UpdateAllInformation();
        }

        private async void RegisterContextMenu_LabelAdded(ContextMenus.RegisterContextMenu sender)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            await CreateLabelPromptName(DebuggingProcessor.Registers[(int)sender.RepresentedRegister]);

            UpdateAllInformation();
        }

        private void RegisterContextMenu_ProgramScrolled(ContextMenus.RegisterContextMenu sender)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            ScrollToProgramOffset(DebuggingProcessor.Registers[(int)sender.RepresentedRegister]);
            // Switch to program view
            mainTabControl.SelectedIndex = 0;
        }

        private void RegisterContextMenu_MemoryScrolled(ContextMenus.RegisterContextMenu sender)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            ScrollAndSelectMemoryOffset(DebuggingProcessor.Registers[(int)sender.RepresentedRegister]);
            // Switch to memory view
            memoryTabControl.SelectedIndex = 0;
        }

        private void ContextMenu_WatchRemoved(ContextMenus.WatchContextMenu sender)
        {
            if (sender.Watch is null)
            {
                return;
            }

            _ = programState.Breakpoints.Remove(sender.Watch);
            UpdateAllInformation();
        }

        private async void RegisterContextMenu_ValueWatchAdded(ContextMenus.RegisterContextMenu sender)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            long? value = await PromptNumberInput("Enter the value to break when equal to", "New Watch");
            if (value is not null)
            {
                _ = programState.Breakpoints.Add(new RegisterValueBreakpoint(sender.RepresentedRegister, (ulong)value.Value));
            }

            UpdateAllInformation();
        }

        private async void RegisterContextMenu_Edited(ContextMenus.RegisterContextMenu sender)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            long? value = await PromptNumberInput("Enter the new value of the register", "Register Edit");
            if (value is not null)
            {
                DebuggingProcessor.Registers[(int)sender.RepresentedRegister] = (ulong)value;
            }

            UpdateAllInformation();
        }

        private async void RegisterContextMenu_PersistentEdited(ContextMenus.RegisterContextMenu sender)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            long? value = await PromptNumberInput("Enter the new persistent value of the register", "Register Persistent Edit");
            if (value is not null)
            {
                DebuggingProcessor.Registers[(int)sender.RepresentedRegister] = (ulong)value;
                programState.PersistentRegisterEdits[sender.RepresentedRegister] = (ulong)value;
            }

            UpdateAllInformation();
        }

        private void RegisterContextMenu_ChangeWatchAdded(ContextMenus.RegisterContextMenu sender)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            _ = programState.Breakpoints.Add(new RegisterChangedBreakpoint(sender.RepresentedRegister,
                DebuggingProcessor.Registers[(int)sender.RepresentedRegister]));

            UpdateAllInformation();
        }

        private async void MemoryContextMenu_Value8WatchAdded(ContextMenus.IAddressContextMenu sender)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            if (sender.Address > (ulong)DebuggingProcessor.Memory.Length - 1)
            {
                await ShowErrorDialog("An 8-bit watch cannot be created here. At least 1 byte of memory is required.", "Watch Creation Failed");
                return;
            }

            long? value = await PromptNumberInput("Enter the value to break when equal to", "New Watch");
            if (value is not null)
            {
                _ = programState.Breakpoints.Add(new MemoryValueBreakpoint(sender.Address, PointerReadSize.Byte, (byte)value.Value));
            }

            UpdateAllInformation();
        }

        private async void MemoryContextMenu_Value16WatchAdded(ContextMenus.IAddressContextMenu sender)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            if (sender.Address > (ulong)DebuggingProcessor.Memory.Length - 2)
            {
                await ShowErrorDialog("A 16-bit watch cannot be created here. At least 2 bytes of memory is required.", "Watch Creation Failed");
                return;
            }

            long? value = await PromptNumberInput("Enter the value to break when equal to", "New Watch");
            if (value is not null)
            {
                _ = programState.Breakpoints.Add(new MemoryValueBreakpoint(sender.Address, PointerReadSize.Word, (ushort)value.Value));
            }

            UpdateAllInformation();
        }

        private async void MemoryContextMenu_Value32WatchAdded(ContextMenus.IAddressContextMenu sender)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            if (sender.Address > (ulong)DebuggingProcessor.Memory.Length - 4)
            {
                await ShowErrorDialog("A 32-bit watch cannot be created here. At least 4 bytes of memory is required.", "Watch Creation Failed");
                return;
            }

            long? value = await PromptNumberInput("Enter the value to break when equal to", "New Watch");
            if (value is not null)
            {
                _ = programState.Breakpoints.Add(new MemoryValueBreakpoint(sender.Address, PointerReadSize.DoubleWord, (uint)value.Value));
            }

            UpdateAllInformation();
        }

        private async void MemoryContextMenu_Value64WatchAdded(ContextMenus.IAddressContextMenu sender)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            if (sender.Address > (ulong)DebuggingProcessor.Memory.Length - 8)
            {
                await ShowErrorDialog("A 64-bit watch cannot be created here. At least 8 bytes of memory is required.", "Watch Creation Failed");
                return;
            }

            long? value = await PromptNumberInput("Enter the value to break when equal to", "New Watch");
            if (value is not null)
            {
                _ = programState.Breakpoints.Add(new MemoryValueBreakpoint(sender.Address, PointerReadSize.QuadWord, (ulong)value.Value));
            }

            UpdateAllInformation();
        }

        private async void MemoryContextMenu_Change8WatchAdded(ContextMenus.IAddressContextMenu sender)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            if (sender.Address > (ulong)DebuggingProcessor.Memory.Length - 1)
            {
                await ShowErrorDialog("An 8-bit watch cannot be created here. At least 1 byte of memory is required.", "Watch Creation Failed");
                return;
            }

            _ = programState.Breakpoints.Add(new MemoryChangedBreakpoint(sender.Address, PointerReadSize.Byte,
                DebuggingProcessor.Memory[sender.Address]));

            UpdateAllInformation();
        }

        private async void MemoryContextMenu_Change16WatchAdded(ContextMenus.IAddressContextMenu sender)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            if (sender.Address > (ulong)DebuggingProcessor.Memory.Length - 2)
            {
                await ShowErrorDialog("A 16-bit watch cannot be created here. At least 2 bytes of memory is required.", "Watch Creation Failed");
                return;
            }

            _ = programState.Breakpoints.Add(new MemoryChangedBreakpoint(sender.Address, PointerReadSize.Word,
                BinaryPrimitives.ReadUInt16LittleEndian(DebuggingProcessor.Memory.AsSpan((int)sender.Address))));

            UpdateAllInformation();
        }

        private async void MemoryContextMenu_Change32WatchAdded(ContextMenus.IAddressContextMenu sender)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            if (sender.Address > (ulong)DebuggingProcessor.Memory.Length - 4)
            {
                await ShowErrorDialog("A 32-bit watch cannot be created here. At least 4 bytes of memory is required.", "Watch Creation Failed");
                return;
            }

            _ = programState.Breakpoints.Add(new MemoryChangedBreakpoint(sender.Address, PointerReadSize.DoubleWord,
                BinaryPrimitives.ReadUInt32LittleEndian(DebuggingProcessor.Memory.AsSpan((int)sender.Address))));

            UpdateAllInformation();
        }

        private async void MemoryContextMenu_Change64WatchAdded(ContextMenus.IAddressContextMenu sender)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            if (sender.Address > (ulong)DebuggingProcessor.Memory.Length - 8)
            {
                await ShowErrorDialog("A 64-bit watch cannot be created here. At least 8 bytes of memory is required.", "Watch Creation Failed");
                return;
            }

            _ = programState.Breakpoints.Add(new MemoryChangedBreakpoint(sender.Address, PointerReadSize.QuadWord,
                BinaryPrimitives.ReadUInt64LittleEndian(DebuggingProcessor.Memory.AsSpan((int)sender.Address))));

            UpdateAllInformation();
        }

        private async void MemoryContextMenu_Edited8(ContextMenus.IAddressContextMenu sender)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            if (sender.Address > (ulong)DebuggingProcessor.Memory.Length - 1)
            {
                await ShowErrorDialog("An 8-bit value cannot be edited here. At least 1 byte of memory is required.", "Memory Edit Failed");
                return;
            }

            long? value = await PromptNumberInput("Enter the new 8-bit value", "Memory Edit");
            if (value is not null)
            {
                DebuggingProcessor.Memory[sender.Address] = (byte)value;
            }

            UpdateAllInformation();
        }

        private async void MemoryContextMenu_PersistentEdited8(ContextMenus.IAddressContextMenu sender)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            if (sender.Address > (ulong)DebuggingProcessor.Memory.Length - 1)
            {
                await ShowErrorDialog("An 8-bit value cannot be edited here. At least 1 byte of memory is required.", "Memory Edit Failed");
                return;
            }

            long? value = await PromptNumberInput("Enter the new persistent 8-bit value", "Memory Persistent Edit");
            if (value is not null)
            {
                DebuggingProcessor.Memory[sender.Address] = (byte)value;
                programState.PersistentMemoryEdits[sender.Address] = (byte)value;
            }

            UpdateAllInformation();
        }

        private async void MemoryContextMenu_Edited16(ContextMenus.IAddressContextMenu sender)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            if (sender.Address > (ulong)DebuggingProcessor.Memory.Length - 1)
            {
                await ShowErrorDialog("A 16-bit value cannot be edited here. At least 2 bytes of memory are required.", "Memory Edit Failed");
                return;
            }

            long? value = await PromptNumberInput("Enter the new 16-bit value", "Memory Edit");
            if (value is not null)
            {
                DebuggingProcessor.WriteMemoryWord(sender.Address, (ushort)value);
            }

            UpdateAllInformation();
        }

        private async void MemoryContextMenu_PersistentEdited16(ContextMenus.IAddressContextMenu sender)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            if (sender.Address > (ulong)DebuggingProcessor.Memory.Length - 1)
            {
                await ShowErrorDialog("A 16-bit value cannot be edited here. At least 2 bytes of memory are required.", "Memory Edit Failed");
                return;
            }

            long? value = await PromptNumberInput("Enter the new persistent 16-bit value", "Memory Persistent Edit");
            if (value is not null)
            {
                DebuggingProcessor.WriteMemoryWord(sender.Address, (ushort)value);
                programState.PersistentMemoryEdits[sender.Address] = (byte)value;
                programState.PersistentMemoryEdits[sender.Address + 1] = (byte)(value >> 8);
            }

            UpdateAllInformation();
        }

        private async void MemoryContextMenu_Edited32(ContextMenus.IAddressContextMenu sender)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            if (sender.Address > (ulong)DebuggingProcessor.Memory.Length - 1)
            {
                await ShowErrorDialog("A 32-bit value cannot be edited here. At least 4 bytes of memory are required.", "Memory Edit Failed");
                return;
            }

            long? value = await PromptNumberInput("Enter the new 32-bit value", "Memory Edit");
            if (value is not null)
            {
                DebuggingProcessor.WriteMemoryDWord(sender.Address, (uint)value);
            }

            UpdateAllInformation();
        }

        private async void MemoryContextMenu_PersistentEdited32(ContextMenus.IAddressContextMenu sender)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            if (sender.Address > (ulong)DebuggingProcessor.Memory.Length - 1)
            {
                await ShowErrorDialog("A 32-bit value cannot be edited here. At least 4 bytes of memory are required.", "Memory Edit Failed");
                return;
            }

            long? value = await PromptNumberInput("Enter the new persistent 32-bit value", "Memory Persistent Edit");
            if (value is not null)
            {
                DebuggingProcessor.WriteMemoryDWord(sender.Address, (uint)value);
                programState.PersistentMemoryEdits[sender.Address] = (byte)value;
                programState.PersistentMemoryEdits[sender.Address + 1] = (byte)(value >> 8);
                programState.PersistentMemoryEdits[sender.Address + 2] = (byte)(value >> 16);
                programState.PersistentMemoryEdits[sender.Address + 3] = (byte)(value >> 24);
            }

            UpdateAllInformation();
        }

        private async void MemoryContextMenu_Edited64(ContextMenus.IAddressContextMenu sender)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            if (sender.Address > (ulong)DebuggingProcessor.Memory.Length - 1)
            {
                await ShowErrorDialog("A 64-bit value cannot be edited here. At least 8 bytes of memory are required.", "Memory Edit Failed");
                return;
            }

            long? value = await PromptNumberInput("Enter the new 64-bit value", "Memory Edit");
            if (value is not null)
            {
                DebuggingProcessor.WriteMemoryQWord(sender.Address, (ulong)value);
            }

            UpdateAllInformation();
        }

        private async void MemoryContextMenu_PersistentEdited64(ContextMenus.IAddressContextMenu sender)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            if (sender.Address > (ulong)DebuggingProcessor.Memory.Length - 1)
            {
                await ShowErrorDialog("A 64-bit value cannot be edited here. At least 8 bytes of memory are required.", "Memory Edit Failed");
                return;
            }

            long? value = await PromptNumberInput("Enter the new persistent 64-bit value", "Memory Persistent Edit");
            if (value is not null)
            {
                DebuggingProcessor.WriteMemoryQWord(sender.Address, (ulong)value);
                programState.PersistentMemoryEdits[sender.Address] = (byte)value;
                programState.PersistentMemoryEdits[sender.Address + 1] = (byte)(value >> 8);
                programState.PersistentMemoryEdits[sender.Address + 2] = (byte)(value >> 16);
                programState.PersistentMemoryEdits[sender.Address + 3] = (byte)(value >> 24);
                programState.PersistentMemoryEdits[sender.Address + 4] = (byte)(value >> 32);
                programState.PersistentMemoryEdits[sender.Address + 5] = (byte)(value >> 40);
                programState.PersistentMemoryEdits[sender.Address + 6] = (byte)(value >> 48);
                programState.PersistentMemoryEdits[sender.Address + 7] = (byte)(value >> 56);
            }

            UpdateAllInformation();
        }

        private void StackGrid_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            ReloadStackView();
        }

        private void StackGrid_PointerWheelChanged(object sender, PointerWheelEventArgs e)
        {
            stackScroll.Value -= Math.CopySign(stackScroll.Bounds.Height / lineHeight / 4, e.Delta.Y);
            UpdateStackView();
        }

        private void stackScroll_Scroll(object sender, Avalonia.Controls.Primitives.ScrollEventArgs e)
        {
            UpdateStackView();
        }

        private void stackBracketCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateStackView();
        }

        private void ContextMenu_EditRemoved(ContextMenus.IAddressContextMenu sender)
        {
            _ = programState.PersistentMemoryEdits.Remove(sender.Address);
            UpdateAllInformation();
        }

        private void RegisterContextMenu_EditRemoved(ContextMenus.RegisterPersistentEditContextMenu sender)
        {
            _ = programState.PersistentRegisterEdits.Remove(sender.RepresentedRegister);
            UpdateAllInformation();
        }

        private async void ContextMenu_AddressCopied(ContextMenus.IAddressContextMenu sender)
        {
            await (Clipboard?.SetTextAsync(sender.Address.ToString("X16")) ?? Task.CompletedTask);
        }

        private async void RegisterContextMenu_ValueCopied(ContextMenus.RegisterContextMenu sender)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            await (Clipboard?.SetTextAsync(DebuggingProcessor.Registers[(int)sender.RepresentedRegister].ToString("X16")) ?? Task.CompletedTask);
        }

        private async void MemoryContextMenu_ValueCopied(ContextMenus.IAddressContextMenu sender)
        {
            if (DebuggingProcessor is null)
            {
                return;
            }

            await (Clipboard?.SetTextAsync(DebuggingProcessor.Memory[sender.Address].ToString("X2")) ?? Task.CompletedTask);
        }

        private async void ResetItem_Click(object sender, RoutedEventArgs e)
        {
            await DeleteProgramSaveState();
        }

        private async void Window_KeyDown(object? sender, KeyEventArgs e)
        {
            if (consoleInputBox.IsFocused)
            {
                // Don't run keyboard shortcuts while user is typing in the console
                return;
            }

            bool consumed = true;
            switch (e.Key)
            {
                case Key.O when e.KeyModifiers == KeyModifiers.Control:
                    await PromptOpenExecutableFile();
                    break;
                case Key.O when e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift):
                    await PromptOpenRawExecutableFile();
                    break;
                case Key.O when e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Alt):
                    await PromptOpenADIFile();
                    break;
                case Key.Q when e.KeyModifiers == KeyModifiers.Control:
                    UnloadExecutable();
                    break;
                case Key.R when e.KeyModifiers == KeyModifiers.Control:
                    await ReloadLastExecutable();
                    break;
                case Key.F5 when e.KeyModifiers == KeyModifiers.None:
                    ResumeExecution();
                    break;
                case Key.C when e.KeyModifiers == KeyModifiers.Control:
                    BreakExecution();
                    break;
                case Key.F11 when e.KeyModifiers == KeyModifiers.None:
                    StepIn();
                    break;
                case Key.F10 when e.KeyModifiers == KeyModifiers.None:
                    StepOver();
                    break;
                case Key.F9 when e.KeyModifiers == KeyModifiers.None:
                    StepOut();
                    break;
                case Key.G when e.KeyModifiers == KeyModifiers.Control:
                    await PromptScrollToProgramOffset();
                    break;
                case Key.G when e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Alt):
                    await PromptScrollAndSelectMemoryOffset();
                    break;
                case Key.B when e.KeyModifiers == KeyModifiers.Control:
                    CreateBreakpointAtCurrentOffset();
                    break;
                case Key.L when e.KeyModifiers == KeyModifiers.Control:
                    await PromptCreateLabelAtCurrentOffset();
                    break;
                case Key.Space when e.KeyModifiers == KeyModifiers.None:
                    await PromptPatchCurrentInstruction();
                    break;
                case Key.S when e.KeyModifiers == KeyModifiers.Control:
                    await PromptSaveSelectedAddress();
                    break;
                case Key.D when e.KeyModifiers == KeyModifiers.Control:
                    DisassembleFromCurrentOffset();
                    break;
                case Key.D when e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift):
                    ReloadDisassembly();
                    break;
                case Key.F1 when e.KeyModifiers == KeyModifiers.None:
                    await OpenAboutWindowDialog();
                    break;
                case Key.R when e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Shift):
                    await DeleteProgramSaveState();
                    break;
                default:
                    consumed = false;
                    break;
            }

            e.Handled = consumed;
        }

        private void Window_Closed(object sender, EventArgs e)
        {
            UnloadExecutable();
        }
    }
}
