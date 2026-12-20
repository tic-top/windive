mod audio;
mod ipc;
mod packetizer;
mod peer;
mod session;

fn main() -> Result<(), Box<dyn std::error::Error>> {
    str0m::crypto::from_feature_flags().install_process_default();
    peer::run()
}
