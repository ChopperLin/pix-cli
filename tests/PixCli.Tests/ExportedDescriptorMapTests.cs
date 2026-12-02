using System.Text.Json.Nodes;
using PixCli.Captures;
using Xunit;

namespace PixCli.Tests;

public class ExportedDescriptorMapTests
{
    [Theory]
    [InlineData("", false)]
    [InlineData("queue->ExecuteCommandLists(1, commandLists);", true)]
    [InlineData("PopulateCommandList_2_2_0();\nqueue->ExecuteCommandLists(1, commandLists);", false)]
    [InlineData("commandLists[0] = GetCommandList(9).Get();\nqueue->ExecuteCommandLists(1, commandLists);", false)]
    [InlineData("commandLists[1] = GetCommandList(2).Get();\nqueue->ExecuteCommandLists(2, commandLists);", true)]
    public void MapsOnlyAnUnambiguousSubmissionOfTheEventRecording(string afterUpdate, bool ambiguous)
    {
        string dir = Directory.CreateTempSubdirectory("pix-cli-export-").FullName;
        void Write(string name, string contents) => File.WriteAllText(Path.Combine(dir, name), contents);
        Write("FrameResources_000.cpp", """
            D3D12_DESCRIPTOR_HEAP_DESC heapDesc = { D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV, 16 };
            device->CreateDescriptorHeap(&heapDesc, IID_PPV_ARGS(&g_descriptorHeap_7));
            CreateDescriptors_0();
            """);
        Write("CommandLists_000.cpp", """
            void PopulateCommandList_2_1_0()
            {
                ID3D12DescriptorHeap* ppHeaps[] = { g_descriptorHeap_7.Get() };
                list->SetDescriptorHeaps(_countof(ppHeaps), ppHeaps);
                // GlobalId = 42
                list->Dispatch(1, 1, 1);
            }
            """);
        Write("Descriptors_000.cpp", """
            void CreateDescriptors_0()
            {
                CreateShaderResourceView_0(GetResource(101).Get(), GetCpuDescriptor(g_descriptorHeap_7.Get(), 3));
            }
            """);
        Write("ModifyDescriptors_000.cpp", """
            void ModifyDescriptors_0()
            {
                CreateShaderResourceView_0(GetResource(202).Get(), GetCpuDescriptor(g_descriptorHeap_7.Get(), 3));
            }
            """);
        Write("RenderFrame.cpp", "    RenderFrame_0();");
        Write("RenderFrameWorker_000.cpp", $$"""
            void RenderFrame_0()
            {
                PopulateCommandList_2_1_0();
                ID3D12CommandList* commandLists[2];
                commandLists[0] = GetCommandList(2).Get();
                queue->ExecuteCommandLists(1, commandLists);
                WaitForGpu();
                ModifyDescriptors_0();
                {{afterUpdate}}
            }
            """);

        Write("fixture.wpix", "GFXA");
        var capture = CaptureFile.Identify(Path.Combine(dir, "fixture.wpix"));
        const string build = "WinPIX_release_2610.28001";
        var receipt = new JsonObject
        {
            ["schema"] = "pix-cli/0.1", ["operation"] = "gpu.export-cpp", ["ok"] = true,
            ["provenance"] = new JsonObject { ["pix"] = new JsonObject { ["buildTag"] = build } },
            ["data"] = new JsonObject { ["input"] = capture.ToKey(), ["outputDirectory"] = dir },
        };
        Write("receipt.json", receipt.ToJsonString());
        var result = ExportedDescriptorMap.Read(Path.Combine(dir, "receipt.json"), capture, build, 42, "Dispatch", [3]);
        if (ambiguous)
        {
            Assert.Contains("submitted more than once", result.Reason);
            Assert.Empty(result.Slots);
        }
        else
        {
            Assert.Null(result.Reason);
            Assert.Equal(101UL, result.Slots[3]["apiObjectId"]!.GetValue<ulong>());
        }
    }

    [Fact]
    public void SupportsMultiFileInitAndWorkersAndScopesCopyDescriptorsToTargetHeap()
    {
        string dir = Directory.CreateTempSubdirectory("pix-cli-export-multi-").FullName;
        void Write(string name, string contents) => File.WriteAllText(Path.Combine(dir, name), contents);
        Write("FrameResources.cpp", """
            void CreateAppResources()
            {
                CreateAppResources_000();
                CreateAppResources_001();
            }
            """);
        Write("FrameResources_000.cpp", """
            D3D12_DESCRIPTOR_HEAP_DESC heapDesc = { D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV, 16 };
            device->CreateDescriptorHeap(&heapDesc, IID_PPV_ARGS(&g_descriptorHeap_7));
            D3D12_DESCRIPTOR_HEAP_DESC heapDesc = { D3D12_DESCRIPTOR_HEAP_TYPE_SAMPLER, 8 };
            device->CreateDescriptorHeap(&heapDesc, IID_PPV_ARGS(&g_descriptorHeap_9));
            CreateDescriptors_0();
            """);
        Write("FrameResources_001.cpp", """
            ModifyDescriptors_Init();
            """);
        Write("CommandLists_000.cpp", """
            void PopulateCommandList_2_1_0()
            {
                ID3D12DescriptorHeap* ppHeaps[] = { g_descriptorHeap_7.Get() };
                list->SetDescriptorHeaps(_countof(ppHeaps), ppHeaps);
                // GlobalId = 42
                list->Dispatch(1, 1, 1);
            }
            """);
        Write("Descriptors_000.cpp", """
            void CreateDescriptors_0()
            {
                CreateShaderResourceView_0(GetResource(101).Get(), GetCpuDescriptor(g_descriptorHeap_7.Get(), 3));
                device->CopyDescriptorsSimple(1, GetCpuDescriptor(g_descriptorHeap_9.Get(), 0), src, D3D12_DESCRIPTOR_HEAP_TYPE_SAMPLER);
            }
            void CreateDescriptors_Frame()
            {
                CreateUnorderedAccessView_0(GetResource(303).Get(), GetCpuDescriptor(g_descriptorHeap_7.Get(), 3));
            }
            """);
        Write("ModifyDescriptors_000.cpp", """
            void ModifyDescriptors_Init()
            {
                CreateShaderResourceView_0(GetResource(202).Get(), GetCpuDescriptor(g_descriptorHeap_7.Get(), 3));
            }
            """);
        Write("RenderFrame.cpp", """
            void RenderFrame()
            {
                RenderFrame_0();
                RenderFrame_1();
            }
            """);
        Write("RenderFrameWorker_000.cpp", """
            void RenderFrame_0()
            {
                CreateDescriptors_Frame();
                PopulateCommandList_2_1_0();
            }
            """);
        Write("RenderFrameWorker_001.cpp", """
            void RenderFrame_1()
            {
                ID3D12CommandList* commandLists[1];
                commandLists[0] = GetCommandList(2).Get();
                queue->ExecuteCommandLists(1, commandLists);
            }
            """);
        Write("fixture.wpix", "GFXA");
        var capture = CaptureFile.Identify(Path.Combine(dir, "fixture.wpix"));
        const string build = "WinPIX_release_2610.28001";
        var receipt = new JsonObject
        {
            ["schema"] = "pix-cli/0.1", ["operation"] = "gpu.export-cpp", ["ok"] = true,
            ["provenance"] = new JsonObject { ["pix"] = new JsonObject { ["buildTag"] = build } },
            ["data"] = new JsonObject { ["input"] = capture.ToKey(), ["outputDirectory"] = dir },
        };
        Write("receipt.json", receipt.ToJsonString());

        // CopyDescriptors_0 touches BOTH heap 7 and heap 9 -> Wait: CreateDescriptors_0 touches heap 7 and has CopyDescriptors -> MUST fail closed!
        var conservative = ExportedDescriptorMap.Read(Path.Combine(dir, "receipt.json"), capture, build, 42, "Dispatch", [3]);
        Assert.Contains("Descriptor copy", conservative.Reason);

        // Move the unrelated sampler CopyDescriptors to its own helper touching only heap 9 -> now heap 7 resolves cleanly to 303!
        Write("Descriptors_000.cpp", """
            void CreateDescriptors_0()
            {
                CreateShaderResourceView_0(GetResource(101).Get(), GetCpuDescriptor(g_descriptorHeap_7.Get(), 3));
            }
            void CreateDescriptors_Samplers()
            {
                device->CopyDescriptorsSimple(1, GetCpuDescriptor(g_descriptorHeap_9.Get(), 0), src, D3D12_DESCRIPTOR_HEAP_TYPE_SAMPLER);
            }
            void CreateDescriptors_Frame()
            {
                CreateUnorderedAccessView_0(GetResource(303).Get(), GetCpuDescriptor(g_descriptorHeap_7.Get(), 3));
            }
            """);
        Write("FrameResources_000.cpp", """
            D3D12_DESCRIPTOR_HEAP_DESC heapDesc = { D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV, 16 };
            device->CreateDescriptorHeap(&heapDesc, IID_PPV_ARGS(&g_descriptorHeap_7));
            D3D12_DESCRIPTOR_HEAP_DESC heapDesc = { D3D12_DESCRIPTOR_HEAP_TYPE_SAMPLER, 8 };
            device->CreateDescriptorHeap(&heapDesc, IID_PPV_ARGS(&g_descriptorHeap_9));
            CreateDescriptors_0();
            CreateDescriptors_Samplers();
            """);
        var resolved = ExportedDescriptorMap.Read(Path.Combine(dir, "receipt.json"), capture, build, 42, "Dispatch", [3]);
        Assert.Null(resolved.Reason);
        Assert.Equal(303UL, resolved.Slots[3]["apiObjectId"]!.GetValue<ulong>());

        // Direct ModifyDescriptors in RenderFrame.cpp fails closed.
        Write("RenderFrame.cpp", """
            void RenderFrame()
            {
                RenderFrame_0();
                ModifyDescriptors_Init();
                RenderFrame_1();
            }
            """);
        var badDispatch = ExportedDescriptorMap.Read(Path.Combine(dir, "receipt.json"), capture, build, 42, "Dispatch", [3]);
        Assert.Contains("RenderFrame.cpp", badDispatch.Reason);
    }
}
