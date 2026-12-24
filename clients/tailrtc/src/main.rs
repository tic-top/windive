mod audio;
mod health;
mod ipc;
mod network;
mod outflow;
mod packetizer;
mod peer;
mod rate;
mod recorder;
mod session;

fn main() -> Result<(), Box<dyn std::error::Error>> {
    str0m::crypto::from_feature_flags().install_process_default();
    peer::run()
}
