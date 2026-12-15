package docker

// Runs DCP's real DockerCliOrchestrator against whatever `docker` is first on PATH (Rulidot's shim, or the Docker
// CLI for comparison), for the whole lifecycle Aspire drives: status, networks, volumes, images, containers (create,
// start, inspect, list, exec, logs, files, attached start, run), events, and the clean-up.
//
// Copy it into a checkout of https://github.com/microsoft/dcp as internal/docker/rulidot_shim_test.go, then, with
// `rulic daemon` running:
//
//   RULIDOT_SHIM_TEST=1 PATH=<dir with docker>:$PATH DOCKER_HOST=... go test ./internal/docker -run TestRulidotShim -v

import (
	"bytes"
	"context"
	"fmt"
	"io"
	"net"
	"os"
	"os/exec"
	"strings"
	"sync"
	"testing"
	"time"

	"github.com/go-logr/logr/testr"
	"github.com/stretchr/testify/require"

	ct "github.com/microsoft/dcp/internal/containers"
	"github.com/microsoft/dcp/pkg/process"
)

type lockedBuffer struct {
	mu  sync.Mutex
	buf bytes.Buffer
}

func (b *lockedBuffer) Write(p []byte) (int, error) {
	b.mu.Lock()
	defer b.mu.Unlock()
	return b.buf.Write(p)
}

func (b *lockedBuffer) Close() error { return nil }

func (b *lockedBuffer) String() string {
	b.mu.Lock()
	defer b.mu.Unlock()
	return b.buf.String()
}

const shimTestImage = "ghcr.io/linuxcontainers/alpine:latest"

func TestRulidotShim(t *testing.T) {
	if os.Getenv("RULIDOT_SHIM_TEST") == "" {
		t.Skip("set RULIDOT_SHIM_TEST=1 to run against the docker on PATH")
	}
	dockerPath, _ := exec.LookPath("docker")
	t.Logf("docker on PATH: %s", dockerPath)

	ctx, cancel := context.WithTimeout(context.Background(), 4*time.Minute)
	defer cancel()
	log := testr.New(t)
	dco := NewDockerCliOrchestrator(log, process.NewOSExecutor(log)).(*DockerCliOrchestrator)

	started := time.Now()
	step := func(name string) {
		t.Logf("=== %s (%.1fs)", name, time.Since(started).Seconds())
	}

	step("CheckStatus")
	status := dco.CheckStatus(ctx, ct.IgnoreCachedRuntimeStatus)
	require.True(t, status.IsHealthy(), "runtime not healthy: %+v", status)

	suffix := fmt.Sprintf("%d", time.Now().UnixNano()%1000000)
	labels := map[string]string{"dcp-shim-test": suffix}
	labelFilter := []ct.LabelFilter{{Key: "dcp-shim-test", Value: suffix}}
	netName, volName := "shimnet"+suffix, "shimvol"+suffix

	containerEvents := make(chan ct.EventMessage, 256)
	containerSub, err := dco.WatchContainers(containerEvents)
	require.NoError(t, err)
	defer containerSub.Cancel()
	networkEvents := make(chan ct.EventMessage, 256)
	networkSub, err := dco.WatchNetworks(networkEvents)
	require.NoError(t, err)
	defer networkSub.Cancel()
	time.Sleep(500 * time.Millisecond) // let the event watchers start

	step("Networks")
	netID, err := dco.CreateNetwork(ctx, ct.CreateNetworkOptions{Name: netName, Labels: labels})
	require.NoError(t, err)
	require.NotEmpty(t, netID)
	_, err = dco.CreateNetwork(ctx, ct.CreateNetworkOptions{Name: netName})
	require.ErrorIs(t, err, ct.ErrAlreadyExists)
	listedNets, err := dco.ListNetworks(ctx, ct.ListNetworksOptions{Filters: ct.ListNetworksFilters{LabelFilters: labelFilter}})
	require.NoError(t, err)
	require.Len(t, listedNets, 1)
	require.Equal(t, netName, listedNets[0].Name)
	require.Equal(t, suffix, listedNets[0].Labels["dcp-shim-test"])
	inspectedNets, err := dco.InspectNetworks(ctx, ct.InspectNetworksOptions{Networks: []string{netName}})
	require.NoError(t, err)
	require.Len(t, inspectedNets, 1)
	require.Equal(t, netID, inspectedNets[0].Id)
	require.NotEmpty(t, inspectedNets[0].Subnets)
	_, err = dco.InspectNetworks(ctx, ct.InspectNetworksOptions{Networks: []string{"nonet" + suffix}})
	require.ErrorIs(t, err, ct.ErrNotFound)

	step("Volumes")
	require.NoError(t, dco.CreateVolume(ctx, ct.CreateVolumeOptions{Name: volName, Labels: labels}))
	listedVols, err := dco.ListVolumes(ctx, ct.ListVolumesOptions{Filters: ct.ListVolumesFilters{LabelFilters: labelFilter}})
	require.NoError(t, err)
	require.Len(t, listedVols, 1)
	inspectedVols, err := dco.InspectVolumes(ctx, ct.InspectVolumesOptions{Volumes: []string{volName}})
	require.NoError(t, err)
	require.Equal(t, volName, inspectedVols[0].Name)
	_, err = dco.InspectVolumes(ctx, ct.InspectVolumesOptions{Volumes: []string{"novol" + suffix}})
	require.ErrorIs(t, err, ct.ErrNotFound)

	step("Images")
	images, err := dco.InspectImages(ctx, ct.InspectImagesOptions{Images: []string{shimTestImage}})
	require.NoError(t, err)
	require.Len(t, images, 1)
	t.Logf("image %s: %s", shimTestImage, images[0].Id)
	_, err = dco.InspectImages(ctx, ct.InspectImagesOptions{Images: []string{"example.invalid/none:1"}})
	require.ErrorIs(t, err, ct.ErrNotFound)
	pulled, err := dco.PullImage(ctx, ct.PullImageOptions{Image: "mcr.microsoft.com/cbl-mariner/busybox:2.0"})
	require.NoError(t, err)
	t.Logf("pulled: %s", pulled)

	step("CreateContainer")
	c1 := "shimc1" + suffix
	c1ID, err := dco.CreateContainer(ctx, ct.CreateContainerOptions{
		Name:          c1,
		Image:         shimTestImage,
		Entrypoint:    "sh",
		Command:       []string{"-c", "echo out-line; echo err-line >&2; exec nc -lk -p 8080 -e echo hi"},
		Env:           []ct.EnvVar{{Name: "A", Value: "1"}, {Name: "B", Value: "two words"}},
		Ports:         []ct.CreateContainerPort{{ContainerPort: 8080}},
		VolumeMounts:  []ct.CreateContainerVolumeMount{{Type: ct.NamedVolumeMount, Source: volName, Target: "/data"}},
		Labels:        labels,
		RestartPolicy: ct.RestartPolicyUnlessStopped,
		PullPolicy:    ct.PullPolicyMissing,
		Networks:      []ct.CreateContainerNetworkOptions{{Name: netName, Aliases: []string{"web", "web.dev.internal"}}},
		Healthcheck:   ct.ContainerHealthcheck{Command: []string{"true"}, Interval: time.Second, Retries: 3},
	})
	require.NoError(t, err)
	require.Len(t, c1ID, 64)

	listed, err := dco.ListContainers(ctx, ct.ListContainersOptions{All: true, Filters: ct.ListContainersFilters{LabelFilters: labelFilter}})
	require.NoError(t, err)
	require.Len(t, listed, 1)
	require.Equal(t, ct.ContainerStatusCreated, listed[0].Status)
	require.Equal(t, c1, listed[0].Name)

	step("StartContainers")
	startedNames, err := dco.StartContainers(ctx, ct.StartContainersOptions{Containers: []string{c1}})
	require.NoError(t, err)
	require.Equal(t, []string{c1}, startedNames)
	_, err = dco.StartContainers(ctx, ct.StartContainersOptions{Containers: []string{"noc" + suffix}})
	require.ErrorIs(t, err, ct.ErrNotFound)

	step("InspectContainers")
	var inspected ct.InspectedContainer
	require.Eventually(t, func() bool {
		result, inspectErr := dco.InspectContainers(ctx, ct.InspectContainersOptions{Containers: []string{c1}})
		if inspectErr != nil || len(result) != 1 {
			return false
		}
		inspected = result[0]
		return inspected.Status == ct.ContainerStatusRunning && inspected.Health != nil && inspected.Health.Status == "healthy"
	}, 30*time.Second, 250*time.Millisecond)
	t.Logf("inspected: status=%s health=%s ports=%v networks=%+v mounts=%+v env[B]=%q",
		inspected.Status, inspected.Health.Status, inspected.Ports, inspected.Networks, inspected.Mounts, inspected.Env["B"])
	require.Equal(t, "two words", inspected.Env["B"])
	var hostPort string
	for _, bindings := range inspected.Ports {
		for _, binding := range bindings {
			hostPort = binding.HostPort
		}
	}
	require.NotEmpty(t, hostPort)
	var onNet *ct.InspectedContainerNetwork
	for i := range inspected.Networks {
		if inspected.Networks[i].Name == netName {
			onNet = &inspected.Networks[i]
		}
	}
	require.NotNil(t, onNet, "not on %s: %+v", netName, inspected.Networks)
	require.Subset(t, onNet.Aliases, []string{"web", "web.dev.internal"})
	_, err = dco.InspectContainers(ctx, ct.InspectContainersOptions{Containers: []string{c1, "noc" + suffix}})
	require.ErrorIs(t, err, ct.ErrIncomplete)

	listed, err = dco.ListContainers(ctx, ct.ListContainersOptions{Filters: ct.ListContainersFilters{LabelFilters: labelFilter, NetworkFilters: []string{netName}}})
	require.NoError(t, err)
	require.Len(t, listed, 1)
	require.Equal(t, ct.ContainerStatusRunning, listed[0].Status)
	require.Contains(t, listed[0].Networks, netName)

	step("Published port")
	conn, err := net.DialTimeout("tcp", "127.0.0.1:"+hostPort, 5*time.Second)
	require.NoError(t, err)
	_ = conn.SetReadDeadline(time.Now().Add(5 * time.Second))
	reply, _ := io.ReadAll(conn)
	_ = conn.Close()
	require.Equal(t, "hi\n", string(reply))

	step("ExecContainer")
	var execOut, execErr lockedBuffer
	exitCh, err := dco.ExecContainer(ctx, ct.ExecContainerOptions{
		Container: c1, WorkingDirectory: "/tmp", Env: []ct.EnvVar{{Name: "X", Value: "y"}},
		Command: "sh", Args: []string{"-c", "pwd; echo $X; cat; echo e >&2; exit 3"},
		StdInStream:          strings.NewReader("from-stdin\n"),
		StreamCommandOptions: ct.StreamCommandOptions{StdOutStream: &execOut, StdErrStream: &execErr},
	})
	require.NoError(t, err)
	require.Equal(t, int32(3), <-exitCh)
	require.Equal(t, "/tmp\ny\nfrom-stdin\n", execOut.String())
	require.Equal(t, "e\n", execErr.String())

	step("CreateFiles")
	require.NoError(t, dco.CreateFiles(ctx, ct.CreateFilesOptions{
		Container: c1, Destination: "/etc/shim", ModTime: time.Now(), Umask: 0o022,
		Entries: []ct.FileSystemEntry{
			{Type: ct.FileSystemEntryTypeFile, Name: "hello.txt", Contents: "hello from DCP\n"},
			{Type: ct.FileSystemEntryTypeDir, Name: "sub", Entries: []ct.FileSystemEntry{{Name: "x.conf", Contents: "x=1\n"}}},
		},
	}))
	var catOut, catErr lockedBuffer
	exitCh, err = dco.ExecContainer(ctx, ct.ExecContainerOptions{
		Container: c1, Command: "cat", Args: []string{"/etc/shim/hello.txt", "/etc/shim/sub/x.conf"},
		StreamCommandOptions: ct.StreamCommandOptions{StdOutStream: &catOut, StdErrStream: &catErr},
	})
	require.NoError(t, err)
	require.Equal(t, int32(0), <-exitCh, catErr.String())
	require.Equal(t, "hello from DCP\nx=1\n", catOut.String())

	step("CaptureContainerLogs")
	stdoutFile, err := os.CreateTemp(t.TempDir(), "stdout")
	require.NoError(t, err)
	stderrFile, err := os.CreateTemp(t.TempDir(), "stderr")
	require.NoError(t, err)
	require.NoError(t, dco.CaptureContainerLogs(ctx, c1, stdoutFile, stderrFile, ct.StreamContainerLogsOptions{Timestamps: true}))
	// The capture runs in the background: wait for its output
	var logOut, logErr []byte
	require.Eventually(t, func() bool {
		logOut, _ = os.ReadFile(stdoutFile.Name())
		logErr, _ = os.ReadFile(stderrFile.Name())
		return bytes.Contains(logOut, []byte(" out-line")) && bytes.Contains(logErr, []byte(" err-line"))
	}, 10*time.Second, 100*time.Millisecond)
	t.Logf("logs: stdout=%q stderr=%q", logOut, logErr)
	require.Contains(t, string(logOut), " out-line")
	require.Contains(t, string(logErr), " err-line")

	step("Connect/DisconnectNetwork")
	require.NoError(t, dco.ConnectNetwork(ctx, ct.ConnectNetworkOptions{Network: "bridge", Container: c1}))
	err = dco.ConnectNetwork(ctx, ct.ConnectNetworkOptions{Network: netName, Container: c1})
	require.ErrorIs(t, err, ct.ErrAlreadyExists)
	require.NoError(t, dco.DisconnectNetwork(ctx, ct.DisconnectNetworkOptions{Network: "bridge", Container: c1}))

	step("StartAttachedContainer")
	c2 := "shimc2" + suffix
	_, err = dco.CreateContainer(ctx, ct.CreateContainerOptions{
		Name: c2, Image: shimTestImage,
		Command: []string{"sh", "-c", "echo attached-out; echo attached-err >&2; exit 5"}, Labels: labels,
	})
	require.NoError(t, err)
	var attachedOut, attachedErr lockedBuffer
	exitCh, err = dco.StartAttachedContainer(ctx, ct.StartAttachedContainerOptions{
		Container:            c2,
		StreamCommandOptions: ct.StreamCommandOptions{StdOutStream: &attachedOut, StdErrStream: &attachedErr},
	})
	require.NoError(t, err)
	require.Equal(t, int32(5), <-exitCh)
	require.Equal(t, "attached-out\n", attachedOut.String())
	require.Equal(t, "attached-err\n", attachedErr.String())

	step("RunContainer")
	c3 := "shimc3" + suffix
	c3ID, err := dco.RunContainer(ctx, ct.RunContainerOptions{CreateContainerOptions: ct.CreateContainerOptions{
		Name: c3, Image: "mcr.microsoft.com/cbl-mariner/busybox:2.0",
		Command: []string{"sh", "-c", "echo ran; exit 7"}, Labels: labels,
	}})
	require.NoError(t, err)
	require.Len(t, c3ID, 64)
	require.Eventually(t, func() bool {
		result, inspectErr := dco.InspectContainers(ctx, ct.InspectContainersOptions{Containers: []string{c3}})
		return inspectErr == nil && result[0].Status == ct.ContainerStatusExited && result[0].ExitCode == 7
	}, 20*time.Second, 250*time.Millisecond)

	step("StopContainers")
	stopped, err := dco.StopContainers(ctx, ct.StopContainersOptions{Containers: []string{c1}, SecondsToKill: 2})
	require.NoError(t, err)
	require.Equal(t, []string{c1}, stopped)

	step("RemoveContainers")
	removed, err := dco.RemoveContainers(ctx, ct.RemoveContainersOptions{Containers: []string{c1, c2, c3}, Force: true})
	require.NoError(t, err)
	require.ElementsMatch(t, []string{c1, c2, c3}, removed)

	step("RemoveVolumes/RemoveNetworks")
	removedVols, err := dco.RemoveVolumes(ctx, ct.RemoveVolumesOptions{Volumes: []string{volName}})
	require.NoError(t, err)
	require.Equal(t, []string{volName}, removedVols)
	removedNets, err := dco.RemoveNetworks(ctx, ct.RemoveNetworksOptions{Networks: []string{netName}})
	require.NoError(t, err)
	require.Equal(t, []string{netName}, removedNets)

	step("Events")
	time.Sleep(time.Second)
	seen := map[string]bool{}
	for drained := false; !drained; {
		select {
		case e := <-containerEvents:
			if e.Actor.ID == c1ID {
				seen["container:"+string(e.Action)] = true
			}
		case e := <-networkEvents:
			if e.Actor.ID == netID {
				seen["network:"+string(e.Action)] = true
			}
		default:
			drained = true
		}
	}
	t.Logf("events seen: %v", seen)
	for _, want := range []string{"container:create", "container:start", "container:die", "container:destroy", "network:create", "network:destroy"} {
		require.True(t, seen[want], "missing event %s", want)
	}
	step("done")
}
