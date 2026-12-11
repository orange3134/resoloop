namespace RLoop.Flux.Deployer

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open FluxSDK.Common
open FluxSDK.Common.Paths
open FluxSDK.ResoniteLink
open FluxSDK.ResoniteLink.Context
open FluxSDK.ResoniteLink.Logging
open ResoniteLink
open RLoop.Core

type FluxSdkDeployer() =
    interface IFluxDeployer with
        member _.DeployAsync(request: FluxDeployRequest, cancellationToken: CancellationToken) : Task<FluxResult> =
            task {
                use stdout = new StringWriter()
                use stderr = new StringWriter()
                let log =
                    { new ILogger with
                        member _.Write message = stdout.WriteLine(message)
                        member _.Diagnostic diagnostic =
                            for item in diagnostic.FlattenedMessages do
                                stderr.WriteLine($"{item.Location.Format()} [{DiagnosticCode.format item.Code}] {item.Contents}") }
                try
                    let store =
                        match Option.ofObj request.LibraryPath with
                        | Some path when not (String.IsNullOrWhiteSpace(path)) -> Store.InitializeWith log [ Path.GetFullPath(path) ]
                        | _ -> Store.Initialize log
                    let config = Config.LoadManifest log (Path.GetFullPath(request.ProjectDirectory)) |> Config.Default
                    use! link = Link.Connect(request.Url, cancellationToken)
                    let context = FluxSdkContext(log = log, link = link, store = store, config = config)
                    let getParent depth =
                        task {
                            let! response = link.GetSlotData(GetSlot(SlotID = request.ParentSlotId, Depth = depth)).WaitAsync(cancellationToken)
                            if not response.Success then failwith response.ErrorInfo
                            return response.Data
                        }

                    let! parent = getParent 1
                    let bare = Loader.DeployTarget.Bare(parent)
                    let target =
                        { bare with
                            InputMap = defaultArg (Option.ofObj request.InputMap) bare.InputMap
                            OutputMap = defaultArg (Option.ofObj request.OutputMap) bare.OutputMap }
                    let modulePath = request.Module.Replace('\\', '/')
                    let path = ModulePath.ofString modulePath
                    let deployment: ProtoGraph.DeploymentTarget =
                        { Module = path; Inputs = target.InputMap; Outputs = target.OutputMap }
                    // The loader replaces every child matching the compiled name. Inspect that name
                    // before it can touch the world, including when the declaration differs from the file.
                    let! packed = ProtoGraph.Pack context deployment
                    let childName =
                        match packed with
                        | Ok slot -> slot.Name.Value
                        | Error error -> raise error
                    let legacyName = Path.GetFileNameWithoutExtension(childName)
                    let namedChildren (slot: Slot) name =
                        if isNull slot.Children then [||]
                        else
                            slot.Children
                            |> Seq.filter (fun child -> not (isNull child.Name) && child.Name.Value = name)
                            |> Seq.toArray
                    if (namedChildren parent childName).Length > 1 then
                        failwith $"Multiple '{childName}' slots exist below '{parent.ID}'. Select a parent with one unambiguous module."
                    if (namedChildren parent legacyName).Length > 0 then
                        failwith $"Parent '{parent.ID}' contains '{legacyName}' from a previous deployment or another object. Choose an empty parent or move the existing slot before deploying '{childName}'."
                    cancellationToken.ThrowIfCancellationRequested()
                    match! Loader.Deploy context path target with
                    | Error error -> return raise error
                    | Ok () ->
                        let! observed = getParent 1
                        match namedChildren observed childName with
                        | [| child |] when not (String.IsNullOrWhiteSpace(child.ID)) ->
                            return FluxResult(true, 0, stdout.ToString(), stderr.ToString(), child.ID)
                        | _ -> return failwith $"Could not identify one module '{childName}' below parent '{request.ParentSlotId}'."
                with
                | :? OperationCanceledException when cancellationToken.IsCancellationRequested ->
                    return raise (OperationCanceledException(cancellationToken))
                | ex ->
                    stderr.WriteLine(ex.ToString())
                    return FluxResult(false, 1, stdout.ToString(), stderr.ToString(), null)
            }
