// Copyright © Tanner Gooding and Contributors. Licensed under the MIT License (MIT). See License.md in the repository root for more information.
//
// Based on the RyuJIT compiler from dotnet/runtime.
// Original source is Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License (MIT).

namespace RyuJitSharp;

public sealed partial class Lowering
{
    private static bool TryGetStoreLclVarsRegisterCount(Compiler compiler, GenTree source, out int registerCount)
    {
        if (source.IsMultiRegNode)
        {
            registerCount = source.GetMultiRegCount(compiler);
            return true;
        }

        if (source.Oper is GT_CALL)
        {
            registerCount = 1;
            return true;
        }

        registerCount = 0;
        return false;
    }

    private static var_types GetStoreLclVarsRegisterType(GenTree source, int registerIndex)
    {
        if (source.IsMultiRegNode)
        {
            return source.GetRegTypeByIndex(checked((byte)registerIndex));
        }

        assert((source.Oper is GT_CALL) && (registerIndex == 0));
        return source.Type;
    }

    private static bool IsDirectReturnRegisterDestination(var_types type, var_types registerType)
    {
        return ((genTypeSize(type) == genTypeSize(registerType)) &&
                (genActualType(type) == genActualType(registerType))) ||
               (varTypeIsSmall(type) && varTypeIsIntegral(registerType) &&
                (genTypeSize(type) <= genTypeSize(registerType)));
    }

    private static bool IsReturnRegisterCaptureType(var_types type, var_types registerType)
    {
        return IsDirectReturnRegisterDestination(type, registerType) ||
               ((type is TYP_INT) && varTypeIsSmall(registerType));
    }

    private GenTreeStoreLclVars? TryLowerStoreLclVarsByExtraction(GenTreeStoreLclVars store)
    {
        var compiler = CompilerInstance;
        var source = store.Data;
        if (!TryGetStoreLclVarsRegisterCount(compiler, source, out var registerCount))
        {
            return null;
        }

        const int noRegister = int.MaxValue - 1;
        var destinationRegisters = new int[store.Count];
        for (var index = 0; index < store.Count; index++)
        {
            ref var destination = ref store.GetDestination(index);
            var type = compiler.lvaGetDesc(destination.LclNum).Type;
            destinationRegisters[index] = int.MaxValue;
            var overlapsRegister = false;
            for (var registerIndex = 0; registerIndex < registerCount; registerIndex++)
            {
                var registerType = GetStoreLclVarsRegisterType(source, registerIndex);
                var registerOffset = source.GetSourceRegisterOffset(compiler, registerIndex);
                var registerEnd = unchecked(registerOffset + genTypeSize(registerType));
                var destinationEnd = unchecked(destination.Offset + genTypeSize(type));
                if ((destination.Offset >= registerEnd) || (destinationEnd <= registerOffset))
                {
                    continue;
                }

                overlapsRegister = true;
                if ((destination.Offset < registerOffset) || (destinationEnd > registerEnd))
                {
                    break;
                }

                if (!Compiler.gtCanExtractRegisterField(varTypeUsesFloatReg(registerType), type,
                    destination.Offset - registerOffset))
                {
                    break;
                }

                if ((varTypeIsGC(registerType) || varTypeIsGC(type)) &&
                    (genActualType(type) != genActualType(registerType)))
                {
                    break;
                }

                destinationRegisters[index] = registerIndex;
                break;
            }

            if (destinationRegisters[index] == int.MaxValue)
            {
                if (overlapsRegister)
                {
                    return null;
                }

                destinationRegisters[index] = noRegister;
            }
        }

        for (var registerIndex = 0; registerIndex < registerCount; registerIndex++)
        {
            var registerType = GetStoreLclVarsRegisterType(source, registerIndex);
            if (!IsReturnRegisterCaptureType(genActualType(registerType), registerType))
            {
                return null;
            }
        }

        var capture = compiler.gtNewStoreLclVarsNode(source, registerCount);
        var registerLocals = new int[registerCount];
        for (var registerIndex = 0; registerIndex < registerCount; registerIndex++)
        {
            var local = compiler.lvaGrabTemp(true, $"Return register {registerIndex}");
            var registerType = GetStoreLclVarsRegisterType(source, registerIndex);
            compiler.lvaGetDesc(local).Type = genActualType(registerType);
            ref var destination = ref capture.GetDestination(registerIndex);
            destination.LclNum = local;
            destination.Offset = source.GetSourceRegisterOffset(compiler, registerIndex);
            registerLocals[registerIndex] = local;
        }

        BlockRange().InsertBefore(store, capture);
        GenTree insertAfter = capture;
        for (var index = 0; index < store.Count; index++)
        {
            ref var destination = ref store.GetDestination(index);
            var type = compiler.lvaGetDesc(destination.LclNum).Type;
            var registerIndex = destinationRegisters[index];
            GenTree value;
            if (registerIndex == noRegister)
            {
                value = compiler.gtNewZeroConNode(genActualType(type));
            }
            else
            {
                var registerOffset = source.GetSourceRegisterOffset(compiler, registerIndex);
                value = compiler.gtNewRegisterFieldExtraction(registerLocals[registerIndex], type,
                    destination.Offset - registerOffset);
            }

            var definition = compiler.gtNewStoreLclVarNode(destination.LclNum, value);
            BlockRange().InsertAfter(insertAfter, definition);
            insertAfter = definition;
        }

        BlockRange().Remove(store);
        JITDUMP($"Lowered multi-local store [{store.TreeId:D6}] by capturing return registers in [{capture.TreeId:D6}] and extracting fields\n");
        return capture;
    }

    private GenTree? LowerStoreLclVars(GenTreeStoreLclVars store)
    {
        var compiler = CompilerInstance;
        var source = store.Data;
        var direct = TryGetStoreLclVarsRegisterCount(compiler, source, out var registerCount) &&
                     (registerCount == store.Count);
        for (var index = 0; direct && (index < registerCount); index++)
        {
            ref var destination = ref store.GetDestination(index);
            var destinationType = compiler.lvaGetDesc(destination.LclNum).Type;
            direct = (destination.Offset == source.GetSourceRegisterOffset(compiler, index)) &&
                     IsDirectReturnRegisterDestination(destinationType,
                         GetStoreLclVarsRegisterType(source, index));
        }

        var registerStore = direct ? store : TryLowerStoreLclVarsByExtraction(store);
        if (registerStore is not null)
        {
            if ((registerStore.Count == 1) && !source.IsMultiRegNode)
            {
                var localNumber = registerStore.GetDestination(0).LclNum;
                ref var descriptor = ref compiler.lvaGetDesc(localNumber);
                var type = descriptor.Type;
                var normalizeOnStore = descriptor.lvNormalizeOnStore;
                var value = source;
                if (normalizeOnStore || (descriptor.lvNormalizeOnLoad && source.Type is TYP_LONG))
                {
                    assert(varTypeIsIntegral(source.Type));
                    value = compiler.gtNewCastNode(TYP_INT, source, fromUnsigned: false,
                        normalizeOnStore ? type : TYP_INT);
                    BlockRange().InsertBefore(registerStore, value);
                }

                assert(value.Type == genActualType(type));
                var definition = compiler.gtNewStoreLclVarNode(localNumber, value);
                BlockRange().InsertBefore(registerStore, definition);
                BlockRange().Remove(registerStore);
                return value == source ? definition : value;
            }

            return registerStore.Next;
        }

        var temp = compiler.lvaGrabTemp(true, "Spilled local for multi-local store");
        ClassLayout? layout;
        if (source.Oper is GT_CALL)
        {
            unsafe
            {
                layout = compiler.typGetObjLayout(source.AsCall().RetClsHnd);
            }
        }
        else
        {
            layout = source.GetLayout(compiler);
        }

        if (layout is null)
        {
            JitExceptionHelpers.ThrowInvalidOperationException(FatalJitErrorCode.StructLocalRequiresALayout);
            return store.Next;
        }

        compiler.lvaSetStruct(temp, layout, unsafeValueClsCheck: false);
        if (source.IsMultiRegNode)
        {
            compiler.lvaGetDesc(temp).IsMultiRegDest = true;
        }

        compiler.lvaSetVarDoNotEnregister(temp, DoNotEnregisterReason.LocalField);
        var spill = compiler.gtNewStoreLclVarNode(temp, source);
        BlockRange().InsertBefore(store, spill);
        for (var index = 0; index < store.Count; index++)
        {
            ref var destination = ref store.GetDestination(index);
            var type = compiler.lvaGetDesc(destination.LclNum).Type;
            var load = compiler.gtNewLclFldNode(type, temp, checked((ushort)destination.Offset));
            var definition = compiler.gtNewStoreLclVarNode(destination.LclNum, load);
            BlockRange().InsertBefore(store, definition);
        }

        BlockRange().Remove(store);
        return spill;
    }
}
