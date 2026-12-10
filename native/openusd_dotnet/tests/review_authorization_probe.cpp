// Copyright (c) marcschier. Licensed under the MIT License.
#include "layer_edit_probe_support.h"
#include "openusd_review_document.h"
#include "pxr/base/plug/registry.h"

#include <filesystem>
#include <fstream>
#include <iostream>
#include <iterator>
#include <memory>

namespace fs = std::filesystem;
using namespace EditProbe;

namespace
{
using Stage = std::unique_ptr<openusd_stage, decltype(&openusd_stage_release)>;
using Layer = std::unique_ptr<openusd_layer, decltype(&openusd_layer_release)>;

extern "C" OPENUSD_DOTNET_API void openusd_review_test_mutate_acknowledged_source();

void Write(const fs::path& path, const std::string& content)
{
    std::ofstream file(path, std::ios::binary | std::ios::trunc);
    file.write(content.data(), static_cast<std::streamsize>(content.size()));
    Require(file.good(), "Could not write the source fixture.");
}

std::string Read(const fs::path& path)
{
    std::ifstream file(path, std::ios::binary);
    Require(file.good(), "Could not read the source fixture.");
    return std::string(std::istreambuf_iterator<char>(file), {});
}

uint64_t Serial(Api& api, openusd_stage* stage)
{
    uint64_t serial = 0;
    api.Ok(openusd_stage_get_change_serial(stage, &serial, &api.error));
    return serial;
}

Bytes Binding(Api& api, openusd_stage* stage)
{
    openusd_edit_buffer* owner = nullptr;
    openusd_edit_buffer_view view{};
    api.Ok(openusd_stage_review_source_binding(stage, &owner, &view, &api.error));
    return Api::Copy(owner, view);
}
}

int main(int argc, char** argv)
{
    try
    {
        Require(argc == 5, "Expected plugin directory, output directory, target, and operation.");
        pxr::PlugRegistry::GetInstance().RegisterPlugins(argv[1]);
        const std::string target = argv[3];
        const std::string operation = argv[4];
        Require(
            (target == "review" && operation == "cycle")
            || (target == "root" && (operation == "export" || operation == "race"))
            || ((target == "root" || target == "sublayer" || target == "session")
                && (operation == "apply" || operation == "restore")),
            "Unknown authorization case.");

        const auto directory = fs::absolute(fs::u8path(argv[2]));
        fs::create_directories(directory);
        const auto source = directory / "root.usda";
        const auto sublayer = directory / "sub.usda";
        const std::string rootBytes =
            "#usda 1.0\n(subLayers = [@sub.usda@])\ndef \"World\"\n{\n double weight = 42\n}\n";
        const std::string sublayerBytes =
            "#usda 1.0\ndef \"FromSublayer\"\n{\n double weight = 5\n}\n";
        Write(source, rootBytes);
        Write(sublayer, sublayerBytes);

        Api api;
        openusd_stage* rawStage = nullptr;
        const auto sourcePath = source.u8string();
        api.Ok(openusd_stage_open_for_review(sourcePath.c_str(), &rawStage, &api.error));
        Stage stage(rawStage, openusd_stage_release);
        openusd_layer* rawRoot = nullptr;
        api.Ok(openusd_stage_get_root_layer(stage.get(), &rawRoot, &api.error));
        Layer root(rawRoot, openusd_layer_release);
        openusd_layer* rawLayer = nullptr;
        uint32_t role = 0;
        Address address{"/World.weight"};
        if (target == "root")
        {
            api.Ok(openusd_stage_get_root_layer(stage.get(), &rawLayer, &api.error));
        }
        else if (target == "sublayer")
        {
            const auto native = pxr::SdfLayer::FindRelativeToLayer(api.Native(root.get()), "sub.usda");
            Require(static_cast<bool>(native), "The verified sublayer must already be resident.");
            const auto identifier = native->GetIdentifier();
            api.Ok(openusd_stage_edit_get_local_layer(
                stage.get(), identifier.data(), identifier.size(), &rawLayer, &api.error));
            role = 4;
            address.path = "/FromSublayer.weight";
        }
        else if (target == "session")
        {
            api.Ok(openusd_stage_get_session_layer(stage.get(), &rawLayer, &api.error));
            role = 1;
            address.path = "/World.denied";
        }
        else
        {
            api.Ok(openusd_stage_edit_get_user_layer(stage.get(), &rawLayer, &api.error));
            role = 2;
        }
        Layer layer(rawLayer, openusd_layer_release);
        const auto state = api.State(layer.get());
        Require(ReadU32(state, 44) == role && (ReadU32(state, 48) & 40u) == 40u,
            "The requested layer must have the expected local, editable role.");
        const auto before = api.Capture(layer.get(), {address});
        const auto binding = Binding(api, stage.get());
        const auto serial = Serial(api, stage.get());
        std::string expectedSourceBytes = rootBytes;

        if (target == "root" && (operation == "export" || operation == "race"))
        {
            api.Native(root.get())->SetComment("trusted resident export");
            openusd_edit_buffer* owner = nullptr;
            openusd_edit_buffer_view view{};
            api.Ok(openusd_stage_review_source_export(stage.get(), &owner, &view, &api.error));
            const auto exported = Api::Copy(owner, view);
            const std::string text(exported.begin(), exported.end());
            Require(text.rfind("#usda 1.0\n", 0) == 0
                && text.find("trusted resident export") != std::string::npos,
                "Source export must contain the exact resident root image.");
            Require(Read(source) == rootBytes,
                "Trusted source export must not write the filesystem.");
            Write(source, text);
            expectedSourceBytes = text;
            if (operation == "race")
            {
                openusd_review_test_mutate_acknowledged_source();
                api.error.required = 0;
                api.message[0] = '\0';
                const auto status = openusd_stage_review_source_acknowledge_publication(
                    stage.get(), &api.error);
                Require(status == OPENUSD_STATUS_NATIVE_ERROR,
                    "A post-acknowledgment edit must require reconciliation.");
                Require(api.message[0] != '\0',
                    "A post-acknowledgment failure must return an actionable diagnostic.");
                Require(api.Native(root.get())->IsDirty(),
                    "A newer resident edit must remain dirty after an acknowledgment race.");
                Require(api.Native(root.get())->GetField(
                    pxr::SdfPath("/World.weight"), pxr::SdfFieldKeys->Default) == pxr::VtValue(99.0),
                    "The newer resident edit must remain intact.");
            }
            else
            {
                api.Ok(openusd_stage_review_source_acknowledge_publication(stage.get(), &api.error));
                Require(!api.Native(root.get())->IsDirty(),
                    "A matched publication must acknowledge the root as clean.");
            }
        }
        else if (target == "review")
        {
            const auto after = api.Apply(layer.get(), before, {SetDouble(address, 47)});
            Require(!after.empty(), "The current review layer must accept an authored edit.");
            const auto restored = api.Restore(layer.get(), after, before);
            Require(!restored.empty(), "The current review layer must restore its authored edit.");
            Require(Bytes(restored.begin() + 44, restored.end()) == Bytes(before.begin() + 44, before.end()),
                "The review restore must reproduce the original authored opinions.");
        }
        else
        {
            if (operation == "apply")
            {
                api.Apply(layer.get(), before, {SetDouble(address, 12)}, OPENUSD_EDIT_NOT_EDITABLE);
            }
            else
            {
                const auto result = api.Restore(layer.get(), before, before, OPENUSD_EDIT_NOT_EDITABLE);
                Require(result.empty(), "A refused restore must not return an authored snapshot.");
            }
            Require(api.message[0] != '\0', "A refused mutation must return an actionable diagnostic.");
            Require(api.Capture(layer.get(), {address}) == before && api.State(layer.get()) == state,
                "A refused mutation must preserve the authored snapshot and editing state.");
            Require(Serial(api, stage.get()) == serial && Binding(api, stage.get()) == binding,
                "A refused mutation must preserve the stage serial and source binding.");
        }
        Require(api.Native(root.get())->GetField(pxr::SdfPath("/World.weight"), pxr::SdfFieldKeys->Default)
            == pxr::VtValue(operation == "race" ? 99.0 : 42.0),
            "The source root must retain the correct post-operation resident opinion.");
        Require(Read(source) == expectedSourceBytes && Read(sublayer) == sublayerBytes,
            "Source and sublayer files must remain unchanged.");
        std::cout << "PASS review authorization: " << target << ' ' << operation << '\n';
        return 0;
    }
    catch (const std::exception& error)
    {
        std::cerr << "FAIL review authorization: " << error.what() << '\n';
        return 1;
    }
}
