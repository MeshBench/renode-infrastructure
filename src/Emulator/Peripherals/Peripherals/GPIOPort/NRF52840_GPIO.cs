//
// Copyright (c) 2010-2021 Antmicro
//
// This file is licensed under the MIT License.
// Full license text is available in 'licenses/MIT.txt'.

using System;
using System.Linq;

using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure.Registers;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.GPIOPort
{
    public class NRF52840_GPIO : BaseGPIOPort, IProvidesRegisterCollection<DoubleWordRegisterCollection>, IDoubleWordPeripheral, IKnownSize
    {
        public NRF52840_GPIO(IMachine machine) : base(machine, NumberOfPins)
        {
            Pins = new Pin[NumberOfPins];
            for(var i = 0; i < Pins.Length; i++)
            {
                Pins[i] = new Pin(this, i);
            }

            RegistersCollection = new DoubleWordRegisterCollection(this);
            DefineRegisters();
        }

        public override void Reset()
        {
            base.Reset();

            RegistersCollection.Reset();

            foreach(var pin in Pins)
            {
                pin.Reset();
            }
            RefreshShadow();

            detectState = false;
        }

        public uint ReadDoubleWord(long offset)
        {
            if(!shadowTried && (offset == (long)Registers.In || offset == (long)Registers.Direction))
            {
                RegisterShadow();
            }
            return RegistersCollection.Read(offset);
        }

        // IN and DIR are what firmware polls: Arduino's digitalRead reads both, and
        // MeshCore's loop calls it on every pass, tens of millions of times a run.
        // Neither read has a side effect, so the CPU answers them from these two
        // words, which every change to a pin rewrites, and skips the bus.
        private void RegisterShadow()
        {
            shadowTried = true;
            var bus = machine.GetSystemBus(this);
            var at = bus.GetRegistrationPoints(this).FirstOrDefault();
            var cpu = bus.GetCPUs().OfType<Antmicro.Renode.Peripherals.CPU.TranslationCPU>().FirstOrDefault();
            if(at == null || cpu == null)
            {
                return;
            }
            shadow = System.Runtime.InteropServices.Marshal.AllocHGlobal(8);
            RefreshShadow();
            cpu.AddMmioShadow(at.Range.StartAddress + (ulong)Registers.In, shadow);
            cpu.AddMmioShadow(at.Range.StartAddress + (ulong)Registers.Direction, shadow + 4);
        }

        internal void RefreshShadow()
        {
            if(shadow == IntPtr.Zero)
            {
                return;
            }
            System.Runtime.InteropServices.Marshal.WriteInt32(shadow, 0, (int)PinsAsValue(pin => pin.InputValue));
            System.Runtime.InteropServices.Marshal.WriteInt32(shadow, 4, (int)PinsAsValue(pin => pin.Direction == PinDirection.Output));
        }

        private bool shadowTried;
        private IntPtr shadow;

        public void WriteDoubleWord(long offset, uint value)
        {
            RegistersCollection.Write(offset, value);
        }

        public override void OnGPIO(int number, bool value)
        {
            if(CheckPinNumber(number))
            {
                Pins[number].InputValue = value;
            }
        }

        public DoubleWordRegisterCollection RegistersCollection { get; }

        public Pin[] Pins { get; }

        public long Size => 0x300;

        public event Action<Pin, bool> PinChanged;

        public event Action Detect;

        private void DefineRegisters()
        {
            // Each register is one 32-bit field, not 32 one-bit fields: firmware
            // polls these in its idle loop (Arduino's digitalRead reads DIR, then
            // IN or OUT), and every field costs its own callbacks on each access.
            // A write still reaches every pin, lowest first, as the per-bit
            // callbacks did.
            Registers.Out.Define(this)
                .WithValueField(0, NumberOfPins,
                    valueProviderCallback: _ => PinsAsValue(pin => pin.OutputValue),
                    writeCallback: (_, value) => ForEachPin(value, (pin, bit) => pin.OutputValue = bit))
            ;

            Registers.OutSet.Define(this)
                .WithValueField(0, NumberOfPins,
                    valueProviderCallback: _ => PinsAsValue(pin => pin.OutputValue),
                    writeCallback: (_, value) => ForEachPin(value, (pin, bit) =>
                    {
                        if(bit)
                        {
                            pin.OutputValue = true;
                        }
                    }))
            ;

            Registers.OutClear.Define(this)
                .WithValueField(0, NumberOfPins,
                    valueProviderCallback: _ => PinsAsValue(pin => pin.OutputValue),
                    writeCallback: (_, value) => ForEachPin(value, (pin, bit) =>
                    {
                        if(bit)
                        {
                            pin.OutputValue = false;
                        }
                    }))
            ;

            Registers.In.Define(this)
                .WithValueField(0, NumberOfPins, FieldMode.Read,
                    valueProviderCallback: _ => PinsAsValue(pin => pin.InputValue))
            ;

            Registers.Direction.Define(this)
                .WithValueField(0, NumberOfPins,
                    valueProviderCallback: _ => PinsAsValue(pin => pin.Direction == PinDirection.Output),
                    writeCallback: (_, value) => ForEachPin(value, (pin, bit) => pin.Direction = bit ? PinDirection.Output : PinDirection.Input))
            ;

            Registers.DirectionSet.Define(this)
                .WithValueField(0, NumberOfPins,
                    valueProviderCallback: _ => PinsAsValue(pin => pin.Direction == PinDirection.Output),
                    writeCallback: (_, value) => ForEachPin(value, (pin, bit) => { if(bit) pin.Direction = PinDirection.Output; }))
            ;

            Registers.DirectionClear.Define(this)
                .WithValueField(0, NumberOfPins,
                    valueProviderCallback: _ => PinsAsValue(pin => pin.Direction == PinDirection.Output),
                    writeCallback: (_, value) => ForEachPin(value, (pin, bit) => { if(bit) pin.Direction = PinDirection.Input; }))
            ;

            Registers.Latch.Define(this)
                .WithTag("LATCH", 0, 32)
            ;

            Registers.DetectMode.Define(this)
                .WithTaggedFlag("DETECTMODE", 0)
                .WithReservedBits(1, 31)
            ;

            Registers.PinConfigure.DefineMany(this, NumberOfPins, (register, idx) =>
            {
                register
                    .WithFlag(0, name: "DIR",
                        writeCallback: (_, val) =>
                        {
                            var newValue = val ? PinDirection.Output : PinDirection.Input;
                            if(newValue != Pins[idx].Direction)
                            {
                                Pins[idx].Direction = newValue;
                            }
                        },
                        valueProviderCallback: _ => Pins[idx].Direction == PinDirection.Output)
                    .WithFlag(1, name: "INPUT",
                        writeCallback: (_, val) => Pins[idx].InputOverride = !val,
                        valueProviderCallback: _ => !Pins[idx].InputOverride)
                    .WithEnumField<DoubleWordRegister, PullMode>(2, 2, name: "PULL",
                        writeCallback: (_, val) =>
                        {
                            Pins[idx].PullMode = val;
                            switch(val)
                            {
                            case PullMode.PullUp:
                                Pins[idx].DefaultValue = true;
                                break;
                            case PullMode.PullDown:
                                Pins[idx].DefaultValue = false;
                                break;
                            default:
                                break;
                            }
                        },
                        valueProviderCallback: _ => Pins[idx].PullMode)
                    .WithReservedBits(4, 4)
                    .WithEnumField<DoubleWordRegister, DriveMode>(8, 3, name: "DRIVE",
                        valueProviderCallback: _ => Pins[idx].DriveMode,
                        writeCallback: (_, val) => Pins[idx].DriveMode = val
                    )
                    .WithReservedBits(11, 5)
                    .WithEnumField<DoubleWordRegister, SenseMode>(16, 2, name: "SENSE",
                        writeCallback: (_, val) =>
                        {
                            if(Pins[idx].SenseMode != val)
                            {
                                Pins[idx].SenseMode = val;
                                UpdateDetect();
                            }
                        },
                        valueProviderCallback: _ => Pins[idx].SenseMode)
                    .WithReservedBits(18, 14)
                ;
            });
        }

        private void UpdateDetect()
        {
            var nextDetectState = Pins.Any(x => x.IsSensing);
            if(nextDetectState != detectState)
            {
                detectState = nextDetectState;
                if(nextDetectState)
                {
                    Detect?.Invoke();
                }
            }
        }

        private bool detectState;

        private ulong PinsAsValue(Func<Pin, bool> bit)
        {
            ulong value = 0;
            for(var id = 0; id < NumberOfPins; id++)
            {
                if(bit(Pins[id]))
                {
                    value |= 1UL << id;
                }
            }
            return value;
        }

        private void ForEachPin(ulong value, Action<Pin, bool> apply)
        {
            for(var id = 0; id < NumberOfPins; id++)
            {
                apply(Pins[id], ((value >> id) & 1) != 0);
            }
        }

        private const int NumberOfPins = 32;

        public class Pin
        {
            public Pin(NRF52840_GPIO parent, int id)
            {
                this.Parent = parent;
                this.Id = id;
            }

            public void Reset()
            {
                Parent.Connections[Id].Set(false);
                InputOverride = false;
                everSet = false;
                bufferedInputValue = false;
                bufferedOutputValue = false;
                direction = PinDirection.Input;
            }

            public bool OutputValue
            {
                get => GetCurrentValue();

                set
                {
                    if(Direction != PinDirection.Output)
                    {
                        bufferedOutputValue = value;
                        return;
                    }

                    Parent.NoisyLog("Setting pin {0} output to {1}", Id, value);
                    Parent.Connections[Id].Set(value);
                    Parent.RefreshShadow();
                }
            }

            public bool InputValue
            {
                get => GetCurrentValue();

                set
                {
                    if(!everSet)
                    {
                        // From here the pin reads its state, not its pull.
                        everSet = true;
                        Parent.RefreshShadow();
                    }

                    if(Direction != PinDirection.Input)
                    {
                        // buffer the value so that it can be used on a next direction change
                        bufferedInputValue = value;
                        return;
                    }

                    if(value == Parent.State[Id])
                    {
                        return;
                    }

                    Parent.NoisyLog("Setting pin {0} input to {1}", Id, value);
                    Parent.State[Id] = value;
                    Parent.RefreshShadow();
                    Parent.PinChanged(this, value);
                    Parent.UpdateDetect();
                }
            }

            // This property is needed as the pull-up and pull-down should be
            // able to override Pin state not matter Direction it is set to.
            public bool DefaultValue
            {
                get => defaultValue;
                set
                {
                    defaultValue = value;
                    Parent.RefreshShadow();
                }
            }

            public PinDirection Direction
            {
                get => direction;

                set
                {
                    if(direction == value)
                    {
                        return;
                    }

                    if(value == PinDirection.Output)
                    {
                        // What drives the pin from outside is still there while
                        // firmware drives it too, and is what it reads once it
                        // lets go. Without this the buffer held whatever it held
                        // at reset - low - and a button on a pull-up that the
                        // firmware borrowed as an output came back held down.
                        bufferedInputValue = Parent.State[Id];
                    }
                    direction = value;
                    if(direction == PinDirection.Input)
                    {
                        // A pin nothing outside has ever driven goes back to
                        // reading its pull, not a level nobody set.
                        if(everSet)
                        {
                            InputValue = bufferedInputValue;
                        }
                    }
                    else
                    {
                        OutputValue = bufferedOutputValue;
                    }
                    Parent.RefreshShadow();
                }
            }

            public bool InputOverride { set; get; }

            public DriveMode DriveMode { set; get; }

            public SenseMode SenseMode { get; set; }

            public PullMode PullMode { get; set; }

            public bool IsSensing
            {
                get
                {
                    if(SenseMode == SenseMode.Disabled)
                    {
                        return false;
                    }

                    return (SenseMode == SenseMode.High && InputValue) || (SenseMode == SenseMode.Low && !InputValue);
                }
            }

            public NRF52840_GPIO Parent { get; }

            public int Id { get; }

            // returns the pin value depending on the currently set direction
            private bool GetCurrentValue()
            {
                if(Direction == PinDirection.Output)
                {
                    return (connection ??= Parent.Connections[Id]).IsSet;
                }
                else
                {
                    return everSet ? Parent.State[Id] : DefaultValue;
                }
            }

            private IGPIO connection;
            private bool everSet;
            private bool defaultValue;
            private bool bufferedInputValue;
            private bool bufferedOutputValue;
            private PinDirection direction;
        }

        public enum SenseMode
        {
            Disabled = 0,
            High = 2,
            Low = 3
        }

        public enum PullMode
        {
            Disabled = 0,
            PullDown = 1,
            PullUp = 3,
        }

        public enum DriveMode
        {
            Standard = 0,
            HighDriveZero,
            HighDriveOne,
            HighDrive,
            OpenZeroStandardOne,
            OpenZeroHighDriveOne,
            StandardZeroOpenOne,
            HighDriveZeroOpenOne
        }

        public enum PinDirection
        {
            Input,
            Output
        }

        private enum Registers
        {
            Out = 0x4,
            OutSet = 0x8,
            OutClear = 0xC,
            In = 0x10,
            Direction = 0x14,
            DirectionSet = 0x18,
            DirectionClear = 0x1C,
            Latch = 0x20,
            DetectMode = 0x24,
            // this is a group of 32 registers for each pin
            PinConfigure = 0x200
        }
    }
}