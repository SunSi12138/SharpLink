using System.Diagnostics.CodeAnalysis;

namespace SharpLink.Server;

internal sealed partial class AdmissionStateKernel
{
    internal AdmissionProgram CreateProgram(
        SharpLinkAdmissionControlOptions options,
        IReadOnlyList<ISharpLinkGeneratedAssemblyManifest> manifests)
        => TryCreateProgram(options, manifests, out var program)
            ? program
            : throw new InvalidOperationException("Admission state is sealed for shutdown.");

    internal bool TryCreateProgram(
        SharpLinkAdmissionControlOptions options,
        IReadOnlyList<ISharpLinkGeneratedAssemblyManifest> manifests,
        [NotNullWhen(true)] out AdmissionProgram? program)
    {
        if (IsDraining)
        {
            program = null;
            return false;
        }

        SharpLinkAdmissionController controller;
        try
        {
            controller = SharpLinkAdmissionController.Create(
                this,
                options,
                manifests,
                _timeProvider,
                ownsKernel: false);
        }
        catch (AdmissionProgramBuildClosedException)
        {
            // The controller has already rolled back any state bindings it acquired.
            program = null;
            return false;
        }
        return TryAttachNewProgram(controller, out program);
    }

    internal AdmissionProgram CreateUpdateProgram(
        AdmissionProgram source,
        SharpLinkAdmissionControlOptions options,
        IReadOnlyList<ISharpLinkGeneratedAssemblyManifest> manifests,
        out AdmissionUpdatePlan updatePlan)
    {
        if (!TryCreateUpdateProgram(source, options, manifests, out var program, out var plan))
            throw new InvalidOperationException("Admission state is sealed for shutdown.");

        updatePlan = plan;
        return program;
    }

    internal bool TryCreateUpdateProgram(
        AdmissionProgram source,
        SharpLinkAdmissionControlOptions options,
        IReadOnlyList<ISharpLinkGeneratedAssemblyManifest> manifests,
        [NotNullWhen(true)] out AdmissionProgram? program,
        [NotNullWhen(true)] out AdmissionUpdatePlan? updatePlan)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!ReferenceEquals(source.Kernel, this))
            throw new InvalidOperationException("Admission update source belongs to a different state kernel.");
        if (IsDraining)
        {
            program = null;
            updatePlan = null;
            return false;
        }

        SharpLinkAdmissionController controller;
        try
        {
            controller = SharpLinkAdmissionController.CreateUpdate(
                this,
                source.Controller,
                options,
                manifests,
                _timeProvider,
                out updatePlan);
        }
        catch (AdmissionProgramBuildClosedException)
        {
            program = null;
            updatePlan = null;
            return false;
        }

        if (TryAttachNewProgram(controller, out program))
            return true;

        updatePlan = null;
        return false;
    }

    private bool TryAttachNewProgram(
        SharpLinkAdmissionController controller,
        [NotNullWhen(true)] out AdmissionProgram? program)
    {
        program = null;
        try
        {
            program = new AdmissionProgram(controller);
            return true;
        }
        catch (AdmissionProgramBuildClosedException)
        {
            return false;
        }
        finally
        {
            if (program is null)
                ReleaseUnpublishedBindings(controller);
        }
    }

    private void ThrowIfProgramBuildClosed()
    {
        // This private marker is only raised by candidate binding/registration gates. The public
        // Try factories must not reinterpret provider, catalog, cleanup, or invariant exceptions.
        if (IsDraining)
            throw new AdmissionProgramBuildClosedException();
    }

    private sealed class AdmissionProgramBuildClosedException() : ObjectDisposedException(nameof(AdmissionStateKernel))
    {
    }
}
